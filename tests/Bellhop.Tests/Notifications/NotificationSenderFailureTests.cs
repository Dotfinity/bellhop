using System.Net.Sockets;
using Bellhop.Notifications;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Bellhop.Tests.Notifications;

/// <summary>
/// How the lease holder's sending fails, and what each failure does to the delivery: a channel that rejects the message,
/// cannot be reached or does not answer in time is retried after the backoff; a destination the outbound rules refuse
/// fails the delivery at once; a rule or channel the holder does not have is retried and then failed; and a store that
/// fails a read or a write is logged, while the other deliveries are still sent.
/// </summary>
public sealed class NotificationSenderFailureTests
{
    private const string _rule = "dead-letters";
    private const string _channel = "ops-hook";

    private static readonly TimeSpan _poll = NotificationSender.PollInterval;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [Trait("Req", "REQ-408")]
    [InlineData(400)]
    [InlineData(401)]
    [InlineData(404)]
    [InlineData(429)]
    [InlineData(500)]
    [InlineData(503)]
    public async Task AChannelThatAnswersAStatusOutside2xx_LeavesTheDeliveryPending_WithTheStatusAsItsReason_AndItIsRetriedAfter10Seconds(int status)
    {
        await using var lifecycle = new AlertsLifecycle();
        await using var webhook = LifecycleWebhook.Start(lifecycle.Clock).AnswerInTurn(status, 200);
        var node = await lifecycle.StartNodeAsync(Hook(webhook.Url));
        var delivery = await lifecycle.CreateDeliveryAsync(_rule);
        await lifecycle.RunUntilAsync(() => webhook.Calls.Count == 1, "the first attempt was made", _poll);

        var rejected = lifecycle.Delivery(delivery.Id);
        (rejected.State, rejected.Attempts, rejected.LastError).Should().Be((NotificationDeliveryState.Pending, 1, $"The channel answered {status}."));
        node.Logged("NotificationDeliveryRetrying").Should().ContainSingle().Which.Value("Delay").Should().Be(TimeSpan.FromSeconds(10));

        await RetriedAfterAsync(lifecycle, webhook, TimeSpan.FromSeconds(10));
        lifecycle.Delivery(delivery.Id).State.Should().Be(NotificationDeliveryState.Sent);
    }

    [Fact]
    [Trait("Req", "REQ-408")]
    public async Task AChannelThatRefusesTheConnection_LeavesTheDeliveryPending_WithAReasonNamingOnlyItsHost_AndItIsRetriedAfter10Seconds()
    {
        await using var lifecycle = new AlertsLifecycle();
        using var closed = ClosedPort.Reserve();
        var url = new Uri($"http://{AlertsLifecycle.Loopback}:{closed.Port}/hooks/secret-path");
        var node = await lifecycle.StartNodeAsync(Hook(url));
        var delivery = await lifecycle.CreateDeliveryAsync(_rule);
        var retrying = node.Logged("NotificationDeliveryRetrying");

        await lifecycle.RunUntilAsync(() => lifecycle.Delivery(delivery.Id).Attempts == 1 && lifecycle.Delivery(delivery.Id).LastError is not null, "the first attempt failed", _poll);

        var rejected = lifecycle.Delivery(delivery.Id);
        rejected.State.Should().Be(NotificationDeliveryState.Pending);
        rejected.LastError.Should().Be($"The channel's host {AlertsLifecycle.Loopback} could not be reached (ConnectionError).");
        rejected.NextAttemptAt.Should().Be(rejected.UpdatedAt + TimeSpan.FromSeconds(10));
        var attempted = lifecycle.Now;
        await lifecycle.RunUntilAsync(() => lifecycle.Delivery(delivery.Id).Attempts == 2, "the second attempt was made", TimeSpan.FromSeconds(10) + _poll);
        (lifecycle.Now - attempted).Should().BeGreaterThanOrEqualTo(TimeSpan.FromSeconds(10));
        node.Logs().Should().NotContain(e => e.Message.Contains("secret-path", StringComparison.Ordinal));
    }

    [Fact]
    [Trait("Req", "REQ-408")]
    public async Task AChannelWhoseHostDoesNotResolve_LeavesTheDeliveryPending_WithAReasonNamingTheHost_AndItIsRetried()
    {
        const string host = "hooks.bellhop.test";
        await using var lifecycle = new AlertsLifecycle();
        lifecycle.Resolver.Fail(host, SocketError.HostNotFound);
        // Only a host a wildcard entry covers is resolved by Bellhop, through the resolver the test controls.
        var node = await lifecycle.StartNodeAsync(Hook(new Uri($"https://{host}/hooks/secret-path")), o => o.DestinationAllowlist = ["*.bellhop.test"]);
        var delivery = await lifecycle.CreateDeliveryAsync(_rule);

        await lifecycle.RunUntilAsync(() => lifecycle.Delivery(delivery.Id).Attempts == 2, "the second attempt was made", TimeSpan.FromSeconds(10) + (2 * _poll));

        var rejected = lifecycle.Delivery(delivery.Id);
        rejected.State.Should().Be(NotificationDeliveryState.Pending);
        rejected.LastError.Should().StartWith($"The channel's host {host} could not be reached (").And.NotContain("secret-path");
        lifecycle.Resolver.CallsFor(host).Should().BeGreaterThanOrEqualTo(2, "each attempt resolved the host again");
        node.Logged("NotificationDeliveryRetrying").Should().HaveCount(2);
    }

    [Fact]
    [Trait("Req", "REQ-408")]
    public async Task AChannelThatDoesNotAnswer_IsGivenUpOn10SecondsAfterTheRequest_NotBefore_AndTheDeliveryIsRetried()
    {
        await using var lifecycle = new AlertsLifecycle();
        await using var webhook = LifecycleWebhook.Start(lifecycle.Clock);
        webhook.Answer = (call, e) => call.Attempt == 1 ? e.HoldAsync() : e.RespondAsync(200);
        var node = await lifecycle.StartNodeAsync(Hook(webhook.Url));
        var delivery = await lifecycle.CreateDeliveryAsync(_rule);
        await lifecycle.RunUntilHeldAsync(() => webhook.Calls.Count == 1, "the request arrived", _poll);
        var sent = webhook.Calls.Single().At;

        await lifecycle.RunAsync(TimeSpan.FromSeconds(9), senders: false);
        await Task.Delay(100, Ct);
        webhook.Server.ClosedByClient.Should().Be(0, "the request timeout has not passed");
        var claimed = lifecycle.Delivery(delivery.Id);
        (claimed.State, claimed.Attempts, claimed.LastError).Should().Be((NotificationDeliveryState.Pending, 1, (string?)null), "the attempt is claimed and still in flight");

        await lifecycle.StepAsync(TimeSpan.FromSeconds(1));
        await Eventually.Async(() => webhook.Server.ClosedByClient == 1, "the request was given up");
        var rejected = lifecycle.Delivery(delivery.Id);
        (rejected.State, rejected.Attempts, rejected.LastError).Should().Be((NotificationDeliveryState.Pending, 1, "The channel did not answer within 10 s."));
        rejected.UpdatedAt.Should().Be(sent + TimeSpan.FromSeconds(10));

        await lifecycle.RunUntilAsync(() => lifecycle.Delivery(delivery.Id).State == NotificationDeliveryState.Sent, "the retry was sent", TimeSpan.FromSeconds(10) + _poll);
        webhook.Calls.Last().At.Should().BeOnOrAfter(rejected.UpdatedAt + TimeSpan.FromSeconds(10));
        node.Logged("NotificationDeliverySent").Should().ContainSingle();
    }

    [Fact]
    [Trait("Req", "REQ-407")]
    [Trait("Req", "INV-411")]
    public async Task ASlowChannelThatAnswersAfter9Seconds_IsSent_WhileTheLeaseIsRenewedOnTime_AndAnotherChannelsDeliveryIsNotHeldUp()
    {
        await using var lifecycle = new AlertsLifecycle();
        await using var slow = LifecycleWebhook.Start(lifecycle.Clock);
        await using var quick = LifecycleWebhook.Start(lifecycle.Clock);
        var answer = new TaskCompletionSource();
        slow.Answer = async (_, e) =>
        {
            await answer.Task;
            await e.RespondAsync(200);
        };
        var node = await lifecycle.StartNodeAsync(a => a
            .AddRule(new NotificationRule { Name = "slow-rule", Trigger = NotificationTrigger.DeadLettered, Channel = "slow" })
            .AddRule(new NotificationRule { Name = "quick-rule", Trigger = NotificationTrigger.DeadLettered, Channel = "quick" })
            .AddChannel(new NotificationChannel { Name = "slow", Type = NotificationChannelType.Webhook, Url = slow.Url })
            .AddChannel(new NotificationChannel { Name = "quick", Type = NotificationChannelType.Webhook, Url = quick.Url }));
        try
        {
            // The next poll comes a few seconds before the next renewal, so the renewal falls inside the slow send.
            await lifecycle.RunUntilAsync(() => NextRenewal(node) - NextPoll(node) == _poll, "the next renewal is a poll after the next poll", TimeSpan.FromSeconds(30));
            var renewal = NextRenewal(node);
            var slowDelivery = await lifecycle.CreateDeliveryAsync("slow-rule");
            var quickDelivery = await lifecycle.CreateDeliveryAsync("quick-rule");
            await lifecycle.RunUntilHeldAsync(() => slow.Calls.Count == 1, "the slow channel has the request", _poll);
            var started = lifecycle.Now;
            await Eventually.Async(() => lifecycle.Delivery(quickDelivery.Id).State == NotificationDeliveryState.Sent, "the other channel's delivery was sent");

            await lifecycle.RunAsync(TimeSpan.FromSeconds(9), senders: false);
            var lease = await lifecycle.LeaseAsync();
            node.Waits.WaitsOf(node.Interval).Should().Contain(renewal, "the duty ran its pass on time while the send was in flight");
            lease.ExpiresAt.Should().Be(renewal + TimeSpan.FromSeconds(60), "the lease was renewed on time");
            lifecycle.Delivery(slowDelivery.Id).State.Should().Be(NotificationDeliveryState.Pending);

            answer.SetResult();
            await lifecycle.ParkedAsync();
            var sent = lifecycle.Delivery(slowDelivery.Id);
            (sent.State, sent.Attempts, sent.UpdatedAt).Should().Be((NotificationDeliveryState.Sent, 1, started + TimeSpan.FromSeconds(9)));
            quick.Calls.Should().ContainSingle().Which.At.Should().Be(started, "the other channel's delivery was sent at the same poll");
        }
        finally
        {
            answer.TrySetResult();
        }
    }

    [Fact]
    [Trait("Req", "REQ-415")]
    [Trait("Req", "INV-401")]
    [Trait("Req", "TECH-98")]
    public async Task ADestinationTheOutboundRulesRefuse_FailsTheDeliveryAtOnce_AfterOneCountedAttempt_WithoutAnythingSent()
    {
        await using var lifecycle = new AlertsLifecycle();
        await using var webhook = LifecycleWebhook.Start(lifecycle.Clock);
        var offTheAllowlist = webhook.Server.Url("/hooks/secret-path", host: "localhost");
        var node = await lifecycle.StartNodeAsync(Hook(offTheAllowlist));
        var delivery = await lifecycle.CreateDeliveryAsync(_rule);

        await lifecycle.RunUntilAsync(() => lifecycle.Delivery(delivery.Id).State == NotificationDeliveryState.Failed, "the delivery failed", _poll);
        await lifecycle.RunAsync(TimeSpan.FromMinutes(15));

        webhook.Server.Connections.Should().Be(0, "nothing was sent to a refused destination");
        var failed = lifecycle.Delivery(delivery.Id);
        failed.Attempts.Should().Be(1);
        failed.LastError.Should().Contain("localhost").And.Contain("allowlist").And.NotContain("secret-path");
        node.Logged("NotificationDeliveryRetrying").Should().BeEmpty("retrying cannot succeed");
        node.Logged("NotificationDeliveryFailed").Should().ContainSingle().Which.Value("Host").Should().Be("localhost");
        node.FailedCount.Should().Be(1);
    }

    public static TheoryData<bool> Undefined => new() { true, false };

    /// <param name="channel">True: the rule's channel is not defined; false: the delivery's rule is not.</param>
    [Theory]
    [Trait("Req", "REQ-408")]
    [Trait("Req", "REQ-415")]
    [MemberData(nameof(Undefined))]
    public async Task ADeliveryWhoseRuleOrChannelTheHolderDoesNotHave_IsRetriedThenFailed_SoItIsNotStuckPending(bool channel)
    {
        await using var lifecycle = new AlertsLifecycle();
        var node = await lifecycle.StartNodeAsync(
            a => a.AddRule(new NotificationRule { Name = _rule, Trigger = NotificationTrigger.DeadLettered, Channel = "nowhere" }),
            o => o.NotificationMaxAttempts = 2);
        var delivery = await lifecycle.CreateDeliveryAsync(channel ? _rule : "removed-rule");

        await lifecycle.RunUntilAsync(() => lifecycle.Delivery(delivery.Id).Attempts == 1, "the first attempt was made", _poll);
        var retried = lifecycle.Delivery(delivery.Id);
        retried.State.Should().Be(NotificationDeliveryState.Pending);
        retried.LastError.Should().StartWith(channel
            ? "No notification channel named \"nowhere\" is defined on this node"
            : "No notification rule named \"removed-rule\" is defined on this node");

        await lifecycle.RunUntilAsync(() => lifecycle.Delivery(delivery.Id).State == NotificationDeliveryState.Failed, "the delivery failed", TimeSpan.FromSeconds(10) + _poll);
        lifecycle.Delivery(delivery.Id).Attempts.Should().Be(2);
        var error = node.Logged("NotificationDeliveryFailed").Should().ContainSingle().Subject;
        (error.Value("Channel"), error.Value("ChannelType")).Should().Be(channel ? ("nowhere", "not defined") : ("(unknown)", "not defined"));
        node.Metrics.Of("bellhop.notifications.failed").Should().ContainSingle()
            .Which.Tag("bellhop.notification.channel").Should().Be(channel ? "nowhere" : "(unknown)");
    }

    [Fact]
    [Trait("Req", "REQ-407")]
    [Trait("Req", "REQ-408")]
    public async Task AFailingReadOfTheDueDeliveries_IsAWarningOnce_ThenDebugWhileItLasts_AndItsEndIsLogged_ThenTheDeliveryIsSent()
    {
        await using var lifecycle = new AlertsLifecycle();
        await using var webhook = LifecycleWebhook.Start(lifecycle.Clock);
        var node = await lifecycle.StartNodeAsync(Hook(webhook.Url));
        node.Store.DueDeliveriesFailure = new TimeoutException("the store is slow");
        var delivery = await lifecycle.CreateDeliveryAsync(_rule);

        var reads = node.Store.DueDeliveryReads;
        await lifecycle.RunUntilAsync(() => node.Store.DueDeliveryReads == reads + 3, "three reads failed", 4 * _poll);
        node.Store.DueDeliveriesFailure = null;
        await lifecycle.RunUntilAsync(() => lifecycle.Delivery(delivery.Id).State == NotificationDeliveryState.Sent, "the delivery was sent", 2 * _poll);

        node.Logged("NotificationSendingFailed").Should().ContainSingle().Which.Level.Should().Be(LogLevel.Warning);
        node.Logged("NotificationSendingStillFailing").Should().HaveCount(2).And.OnlyContain(e => e.Level == LogLevel.Debug);
        var recovered = node.Logged("NotificationSendingRecovered").Should().ContainSingle().Subject;
        (recovered.Level, recovered.Value("FailedPolls")).Should().Be((LogLevel.Information, (object?)3));
        webhook.Calls.Should().ContainSingle();
    }

    public static TheoryData<bool> FailedWrites => new() { true, false };

    /// <param name="claim">True: the claim of the attempt throws; false: the write of its outcome does.</param>
    [Theory]
    [Trait("Req", "REQ-407")]
    [Trait("Req", "REQ-408")]
    [MemberData(nameof(FailedWrites))]
    public async Task AClaimOrOutcomeWriteThatThrows_IsLogged_LeavesThatDeliveryToBeTriedAgain_AndTheNextDeliveryIsStillSent(bool claim)
    {
        await using var lifecycle = new AlertsLifecycle();
        await using var webhook = LifecycleWebhook.Start(lifecycle.Clock);
        var node = await lifecycle.StartNodeAsync(Hook(webhook.Url));
        var first = await lifecycle.CreateDeliveryAsync(_rule, "job-1");
        var second = await lifecycle.CreateDeliveryAsync(_rule, "job-2");
        var failures = 0;
        node.Store.FailDeliveryUpdate = u =>
            u.Id == first.Id && (claim ? u.State == NotificationDeliveryState.Pending : u.State == NotificationDeliveryState.Sent) && Interlocked.Exchange(ref failures, 1) == 0
                ? new TimeoutException("the write timed out")
                : null;

        await lifecycle.RunUntilAsync(() => lifecycle.Delivery(second.Id).State == NotificationDeliveryState.Sent, "the second delivery was sent", _poll);
        var write = node.Logged("NotificationDeliveryWriteFailed").Should().ContainSingle().Subject;
        (write.Level, write.Value("DeliveryId"), write.Value("Write"))
            .Should().Be((LogLevel.Warning, (object?)first.Id, (object?)(claim ? "claim attempt 1" : "record it as sent after attempt 1")));
        write.Exception.Should().BeOfType<TimeoutException>();
        var left = lifecycle.Delivery(first.Id);
        (left.State, left.Attempts).Should().Be((NotificationDeliveryState.Pending, claim ? 0 : 1), "the delivery stays as the store last recorded it");
        webhook.Calls.Count(c => c.DeliveryId == first.Id).Should().Be(claim ? 0 : 1, "an unclaimed attempt sends nothing");

        await lifecycle.RunUntilAsync(() => lifecycle.Delivery(first.Id).State == NotificationDeliveryState.Sent, "the first delivery was sent", TimeSpan.FromSeconds(10) + _poll);
        webhook.Calls.Where(c => c.DeliveryId == first.Id).Select(c => c.Attempt).Should().Equal(claim ? [1] : [1, 2], "a sent message whose outcome was lost is sent again");
    }

    [Fact]
    [Trait("Req", "REQ-407")]
    [Trait("Req", "REQ-408")]
    [Trait("Req", "INV-411")]
    public async Task AnUnexpectedFailureWhileHandlingOneDelivery_IsLoggedAsAnError_WithoutCancellingTheOtherSendsOfItsPoll_AndTheSenderGoesOn()
    {
        await using var lifecycle = new AlertsLifecycle();
        await using var webhook = LifecycleWebhook.Start(lifecycle.Clock);
        var sink = new BreakingLoggerProvider();
        var node = await lifecycle.StartNodeAsync(Hook(webhook.Url), configure: b => b.Services.AddSingleton<ILoggerProvider>(sink));
        var first = await lifecycle.CreateDeliveryAsync(_rule, "job-1");
        var second = await lifecycle.CreateDeliveryAsync(_rule, "job-2");
        sink.BreakOnSentOf(first.Id);

        // The second channel answers only once the first delivery's handling has thrown, so a cancelled poll would cut it off.
        webhook.Answer = async (call, e) =>
        {
            if (call.DeliveryId == second.Id)
            {
                await sink.Broke;
                await Task.Delay(200, Ct);
            }

            await e.RespondAsync(200);
        };
        await lifecycle.RunUntilAsync(() => lifecycle.Delivery(second.Id).State == NotificationDeliveryState.Sent, "the second delivery was sent", _poll);

        lifecycle.Delivery(first.Id).State.Should().Be(NotificationDeliveryState.Sent, "its write landed before the log entry after it threw");
        var error = node.Logged("NotificationSendingError").Should().ContainSingle().Subject;
        (error.EventId.Id, error.Level, error.Value("What")).Should().Be((1074, LogLevel.Error, (object?)$"notification delivery {first.Id}"));
        error.Exception!.ToString().Should().Contain(BreakingLoggerProvider.Failure);

        var third = await lifecycle.CreateDeliveryAsync(_rule, "job-3");
        await lifecycle.RunUntilAsync(() => lifecycle.Delivery(third.Id).State == NotificationDeliveryState.Sent, "a later delivery was sent", _poll);
        webhook.Calls.Select(c => c.DeliveryId).Should().BeEquivalentTo([first.Id, second.Id, third.Id]);

        await lifecycle.StopNodeAsync(node);
        (await lifecycle.Store.GetNotificationLeaseAsync(Ct)).Should().BeNull("the node stopped cleanly and released the lease");
        node.Logged("NotificationLeaseReleased").Should().ContainSingle();
    }

    private static Action<BellhopAlertsBuilder> Hook(Uri url) => alerts => alerts
        .AddRule(new NotificationRule { Name = _rule, Trigger = NotificationTrigger.DeadLettered, Channel = _channel })
        .AddChannel(new NotificationChannel { Name = _channel, Type = NotificationChannelType.Webhook, Url = url });

    /// <summary>Runs until the next attempt, and checks it came at the first poll once <paramref name="backoff"/> had passed.</summary>
    private static async Task RetriedAfterAsync(AlertsLifecycle lifecycle, LifecycleWebhook webhook, TimeSpan backoff)
    {
        var calls = webhook.Calls.Count;
        var last = webhook.Calls.Last().At;
        await lifecycle.RunUntilAsync(() => webhook.Calls.Count > calls, "the delivery was retried", backoff + _poll);
        (webhook.Calls.Last().At - last).Should().BeGreaterThanOrEqualTo(backoff, "not retried before the backoff").And.BeLessThan(backoff + _poll);
    }

    private static DateTimeOffset NextPoll(LifecycleNode node) => node.Waits.WaitsOf(_poll)[^1] + _poll;

    private static DateTimeOffset NextRenewal(LifecycleNode node) => node.Waits.WaitsOf(node.Interval)[^1] + node.Interval;

    /// <summary>A log sink that throws on the entry that says one delivery was sent, as a broken logging provider would.</summary>
    private sealed class BreakingLoggerProvider : ILoggerProvider
    {
        public const string Failure = "The log sink broke.";

        private readonly TaskCompletionSource _broke = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private long _deliveryId = -1;

        public Task Broke => _broke.Task;

        public void BreakOnSentOf(long deliveryId) => Interlocked.Exchange(ref _deliveryId, deliveryId);

        public ILogger CreateLogger(string categoryName) => new Breaking(this);

        public void Dispose()
        {
        }

        private sealed class Breaking(BreakingLoggerProvider provider) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                if (eventId.Name == "NotificationDeliverySent"
                    && state is IReadOnlyList<KeyValuePair<string, object?>> values
                    && values.Any(v => v.Key == "DeliveryId" && Equals(v.Value, Interlocked.Read(ref provider._deliveryId))))
                {
                    provider._broke.TrySetResult();
                    throw new InvalidOperationException(Failure);
                }
            }
        }
    }
}
