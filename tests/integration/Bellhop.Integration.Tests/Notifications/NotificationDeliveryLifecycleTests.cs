using Bellhop.Notifications;
using Microsoft.Extensions.Logging;

namespace Bellhop.Tests.Notifications;

/// <summary>
/// A delivery's way from Pending to Sent or Failed on alerts nodes the tests host, against a webhook on the loopback
/// address: how many attempts it gets and how far apart, where a rejection is retried and where it fails the delivery,
/// that a sent delivery is never sent again, and that attempts counted by one lease holder carry over to the next.
/// </summary>
public sealed class NotificationDeliveryLifecycleTests
{
    private const string _rule = "dead-letters";
    private const string _channel = "ops-hook";
    private const string _failed = "bellhop.notifications.failed";

    private static readonly TimeSpan _poll = NotificationSender.PollInterval;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "REQ-412")]
    [Trait("Req", "REQ-408")]
    [Trait("Req", "REQ-415")]
    public async Task WithTheDefaults_AChannelThatRejectsEveryMessage_IsAttemptedFiveTimes_ThenTheDeliveryIsFailed_AndNeverASixthTime()
    {
        await using var lifecycle = new AlertsLifecycle();
        await using var webhook = LifecycleWebhook.Start(lifecycle.Clock).AnswerWith(500);
        await lifecycle.StartNodeAsync(Hook(webhook));
        var delivery = await lifecycle.CreateDeliveryAsync(_rule);

        await lifecycle.RunUntilAsync(() => lifecycle.Delivery(delivery.Id).State == NotificationDeliveryState.Failed, "the delivery failed", TimeSpan.FromMinutes(25));
        await lifecycle.RunAsync(TimeSpan.FromHours(1));

        webhook.Calls.Select(c => (c.DeliveryId, c.Attempt)).Should().Equal(Enumerable.Range(1, 5).Select(a => (delivery.Id, a)));
        var failed = lifecycle.Delivery(delivery.Id);
        (failed.State, failed.Attempts, failed.LastError).Should().Be((NotificationDeliveryState.Failed, 5, "The channel answered 500."));
    }

    [Fact]
    [Trait("Req", "REQ-412")]
    [Trait("Req", "TECH-12")]
    public async Task TheAttempts_ComeAfterTheBackoffAndWithinAPollOfIt_SoTheirGapsNeverShrink_AndTheFiveSpanAbout20Minutes()
    {
        await using var lifecycle = new AlertsLifecycle();
        await using var webhook = LifecycleWebhook.Start(lifecycle.Clock).AnswerWith(503);
        await lifecycle.StartNodeAsync(Hook(webhook));
        var delivery = await lifecycle.CreateDeliveryAsync(_rule);

        await lifecycle.RunUntilAsync(() => lifecycle.Delivery(delivery.Id).State == NotificationDeliveryState.Failed, "the delivery failed", TimeSpan.FromMinutes(25));

        var at = webhook.Calls.Select(c => c.At).ToList();
        at.Should().HaveCount(5);
        (at[0] - delivery.CreatedAt).Should().BeLessThanOrEqualTo(_poll, "a new delivery is due at once, so the next poll sends it");
        var gaps = at.Zip(at.Skip(1), (earlier, later) => later - earlier).ToList();
        for (var k = 1; k <= 4; k++)
        {
            gaps[k - 1].Should().BeGreaterThanOrEqualTo(NotificationBackoff.After(k), "attempt {0} is not retried before its backoff", k)
                .And.BeLessThan(NotificationBackoff.After(k) + _poll, "attempt {0} is retried at the first poll after its backoff", k);
        }

        gaps.Should().BeInAscendingOrder("the gaps never shrink");
        gaps[0].Should().BeCloseTo(TimeSpan.FromSeconds(10), _poll, "the first retry comes about 10 seconds after the first attempt");
        gaps[^1].Should().BeCloseTo(TimeSpan.FromMinutes(10), _poll, "the last gap is about 10 minutes");
        (at[^1] - at[0]).Should().BeCloseTo(TimeSpan.FromMinutes(20), TimeSpan.FromSeconds(30), "the five attempts span about 20 minutes");
    }

    [Theory]
    [Trait("Req", "REQ-412")]
    [Trait("Req", "REQ-415")]
    [InlineData(1)]
    [InlineData(3)]
    public async Task WithNotificationMaxAttemptsConfigured_AChannelThatRejectsEveryMessage_IsAttemptedThatManyTimes_ThenTheDeliveryIsFailed(int maxAttempts)
    {
        await using var lifecycle = new AlertsLifecycle();
        await using var webhook = LifecycleWebhook.Start(lifecycle.Clock).AnswerWith(500);
        await lifecycle.StartNodeAsync(Hook(webhook), o => o.NotificationMaxAttempts = maxAttempts);
        var delivery = await lifecycle.CreateDeliveryAsync(_rule);

        await lifecycle.RunUntilAsync(() => lifecycle.Delivery(delivery.Id).State == NotificationDeliveryState.Failed, "the delivery failed", TimeSpan.FromMinutes(15));
        await lifecycle.RunAsync(TimeSpan.FromMinutes(30));

        webhook.Calls.Select(c => c.Attempt).Should().Equal(Enumerable.Range(1, maxAttempts));
        lifecycle.Delivery(delivery.Id).Attempts.Should().Be(maxAttempts);
    }

    [Fact]
    [Trait("Req", "REQ-408")]
    [Trait("Req", "REQ-415")]
    [Trait("Req", "REQ-412")]
    public async Task AnAttemptBeforeTheLast_ThatIsRejected_LeavesTheDeliveryPendingUntilItsBackoffHasPassed_WithAWarning_ButNoErrorAndNoCount()
    {
        await using var lifecycle = new AlertsLifecycle();
        await using var webhook = LifecycleWebhook.Start(lifecycle.Clock).AnswerWith(500);
        var node = await lifecycle.StartNodeAsync(Hook(webhook), o => o.NotificationMaxAttempts = 3);
        var delivery = await lifecycle.CreateDeliveryAsync(_rule);
        await lifecycle.RunUntilAsync(() => webhook.Calls.Count == 2, "the second attempt was made", TimeSpan.FromMinutes(1));

        var pending = lifecycle.Delivery(delivery.Id);
        var second = webhook.Calls.Last().At;
        (pending.State, pending.Attempts, pending.LastError).Should().Be((NotificationDeliveryState.Pending, 2, "The channel answered 500."));
        pending.NextAttemptAt.Should().Be(second + TimeSpan.FromMinutes(2), "the backoff after the second attempt is 2 minutes");
        node.Logged("NotificationDeliveryRetrying").Should().HaveCount(2).And.OnlyContain(e => e.Level == LogLevel.Warning);
        node.Logged("NotificationDeliveryFailed").Should().BeEmpty("the delivery has an attempt left");
        node.Logs().Where(e => e.Level >= LogLevel.Error).Should().BeEmpty();
        node.FailedCount.Should().Be(0);

        await lifecycle.RunUntilAsync(() => lifecycle.Now >= second + TimeSpan.FromMinutes(2) - TimeSpan.FromSeconds(1), "the backoff has all but passed", TimeSpan.FromMinutes(3));
        webhook.Calls.Should().HaveCount(2, "the delivery is not retried before its backoff has passed");

        await lifecycle.RunUntilAsync(() => webhook.Calls.Count == 3, "the third attempt was made", _poll + TimeSpan.FromSeconds(1));
        webhook.Calls.Last().At.Should().BeOnOrAfter(second + TimeSpan.FromMinutes(2));
    }

    [Fact]
    [Trait("Req", "REQ-415")]
    [Trait("Req", "TECH-98")]
    [Trait("Req", "NFR-41")]
    public async Task TheLastAttemptRejected_FailsTheDelivery_LogsOneErrorNamingTheRuleAndTheChannel_AndCountsItOnceWithBothAsTags()
    {
        await using var lifecycle = new AlertsLifecycle();
        await using var webhook = LifecycleWebhook.Start(lifecycle.Clock).AnswerWith(502);
        var node = await lifecycle.StartNodeAsync(Hook(webhook), o => o.NotificationMaxAttempts = 3);
        var delivery = await lifecycle.CreateDeliveryAsync(_rule);

        await lifecycle.RunUntilAsync(() => lifecycle.Delivery(delivery.Id).State == NotificationDeliveryState.Failed, "the delivery failed", TimeSpan.FromMinutes(5));
        await lifecycle.RunAsync(TimeSpan.FromMinutes(15));

        var error = node.Logged("NotificationDeliveryFailed").Should().ContainSingle().Subject;
        error.Level.Should().Be(LogLevel.Error);
        (error.EventId.Id, error.Value("Rule"), error.Value("Channel"), error.Value("ChannelType"), error.Value("Host"), error.Value("Attempts"), error.Value("Reason"))
            .Should().Be((1068, (object?)_rule, (object?)_channel, (object?)"Webhook", (object?)AlertsLifecycle.Loopback, (object?)3, (object?)"The channel answered 502."));
        node.Logs().Where(e => e.Level >= LogLevel.Error).Should().ContainSingle();
        node.Logs().Should().NotContain(e => e.Message.Contains(webhook.Url.AbsolutePath, StringComparison.Ordinal), "a webhook URL is a secret: logs name its host at most");
        lifecycle.Delivery(delivery.Id).LastError.Should().NotContain(webhook.Url.AbsolutePath);

        var counted = node.Metrics.Of(_failed).Should().ContainSingle().Subject;
        counted.Value.Should().Be(1);
        (counted.Tag("bellhop.notification.rule"), counted.Tag("bellhop.notification.channel")).Should().Be(((object?)_rule, (object?)_channel));
    }

    [Fact]
    [Trait("Req", "REQ-407")]
    [Trait("Req", "REQ-408")]
    public async Task AChannelThatAcceptsOnALaterAttempt_HasTheDeliveryMarkedSent_WithThatAttemptCounted_AndNoAttemptFollows()
    {
        await using var lifecycle = new AlertsLifecycle();
        await using var webhook = LifecycleWebhook.Start(lifecycle.Clock).AnswerInTurn(500, 404, 204);
        var node = await lifecycle.StartNodeAsync(Hook(webhook));
        var delivery = await lifecycle.CreateDeliveryAsync(_rule);

        await lifecycle.RunUntilAsync(() => lifecycle.Delivery(delivery.Id).State == NotificationDeliveryState.Sent, "the delivery was sent", TimeSpan.FromMinutes(5));
        await lifecycle.RunAsync(TimeSpan.FromMinutes(30));

        webhook.Calls.Select(c => c.Attempt).Should().Equal(1, 2, 3);
        var sent = lifecycle.Delivery(delivery.Id);
        (sent.State, sent.Attempts, sent.Node).Should().Be((NotificationDeliveryState.Sent, 3, node.Id));
        sent.LastError.Should().Be("The channel answered 404.", "a sent delivery keeps why its last failed attempt failed");
        node.Logged("NotificationDeliverySent").Should().ContainSingle().Which.Value("Attempt").Should().Be(3);
        node.Logged("NotificationDeliveryFailed").Should().BeEmpty();
        node.FailedCount.Should().Be(0);
    }

    [Fact]
    [Trait("Req", "REQ-407")]
    [Trait("Req", "INV-411")]
    public async Task ASentDelivery_IsNeverAttemptedAgain_NeitherByItsSenderNorByTheNextLeaseHolder()
    {
        await using var lifecycle = new AlertsLifecycle();
        await using var webhook = LifecycleWebhook.Start(lifecycle.Clock);
        var a1 = await lifecycle.StartNodeAsync(Hook(webhook));
        var a2 = await lifecycle.StartNodeAsync(Hook(webhook));
        var delivery = await lifecycle.CreateDeliveryAsync(_rule);
        await lifecycle.RunUntilAsync(() => lifecycle.Delivery(delivery.Id).State == NotificationDeliveryState.Sent, "the delivery was sent", TimeSpan.FromMinutes(1));
        await lifecycle.RunAsync(TimeSpan.FromMinutes(5));

        await lifecycle.StopNodeAsync(a1);
        await lifecycle.RunUntilAsync(() => lifecycle.Store.GetNotificationLeaseAsync(Ct).Result?.Node == a2.Id, "a2 took the lease", TimeSpan.FromMinutes(1));
        await lifecycle.RunAsync(TimeSpan.FromMinutes(30));

        webhook.Calls.Should().ContainSingle();
        var sent = lifecycle.Delivery(delivery.Id);
        (sent.State, sent.Attempts, sent.Node).Should().Be((NotificationDeliveryState.Sent, 1, a1.Id));
        a2.Store.DeliveryUpdates.Should().BeEmpty("a2 found nothing due: it claimed no attempt");
    }

    public static TheoryData<bool> Handovers => new() { true, false };

    /// <param name="graceful">True: a1 stops and releases the lease; false: a1 crashes, and a2 takes the lease once it expired.</param>
    [Theory]
    [Trait("Req", "REQ-412")]
    [Trait("Req", "INV-411")]
    [Trait("Req", "REQ-415")]
    [MemberData(nameof(Handovers))]
    public async Task ADeliveryAttemptedByOneHolder_IsContinuedByTheNextWithTheAttemptsAlreadyCounted_SoItGetsAtMostNotificationMaxAttempts(bool graceful)
    {
        await using var lifecycle = new AlertsLifecycle();
        await using var webhook = LifecycleWebhook.Start(lifecycle.Clock).AnswerWith(500);
        var a1 = await lifecycle.StartNodeAsync(Hook(webhook));
        var a2 = await lifecycle.StartNodeAsync(Hook(webhook));
        var delivery = await lifecycle.CreateDeliveryAsync(_rule);
        await lifecycle.RunUntilAsync(() => webhook.Calls.Count == 2, "a1 made two attempts", TimeSpan.FromMinutes(1));
        var second = webhook.Calls.Last().At;

        if (!graceful)
        {
            a1.Store.NotificationFailure = new IOException("a1 crashed");
        }

        await lifecycle.StopNodeAsync(a1);
        (await lifecycle.Store.GetNotificationLeaseAsync(Ct) is null).Should().Be(graceful, "only a graceful stop releases the lease");
        await lifecycle.RunUntilAsync(() => lifecycle.Delivery(delivery.Id).State == NotificationDeliveryState.Failed, "the delivery failed", TimeSpan.FromMinutes(25));
        await lifecycle.RunAsync(TimeSpan.FromMinutes(30));

        webhook.Calls.Select(c => (c.DeliveryId, c.Attempt)).Should().Equal(Enumerable.Range(1, 5).Select(a => (delivery.Id, a)), "a2 went on from attempt 3");
        webhook.Calls.ElementAt(2).At.Should().BeOnOrAfter(second + NotificationBackoff.After(2), "a2 waited out the backoff a1 set");
        lifecycle.Delivery(delivery.Id).Node.Should().Be(a2.Id);
        a1.Logged("NotificationDeliveryRetrying").Select(e => e.Value("Attempt")).Should().Equal(1, 2);
        a2.Logged("NotificationDeliveryRetrying").Select(e => e.Value("Attempt")).Should().Equal(3, 4);
        a2.Logged("NotificationDeliveryFailed").Should().ContainSingle().Which.Value("Attempts").Should().Be(5);
        (a1.FailedCount, a2.FailedCount).Should().Be((0, 1));
    }

    [Fact]
    [Trait("Req", "REQ-409")]
    [Trait("Req", "REQ-407")]
    [Trait("Req", "INV-411")]
    public async Task ATestDeliveryRequestedInTheStoreWithoutTheLease_IsSentThroughTheRulesChannel_ByTheNodeThatHoldsTheLease()
    {
        await using var lifecycle = new AlertsLifecycle();
        await using var webhook = LifecycleWebhook.Start(lifecycle.Clock);
        var holder = await lifecycle.StartNodeAsync(Hook(webhook));

        var requested = (await lifecycle.Store.RequestNotificationTestAsync(_rule, "dashboard-node", Ct))!;
        (requested.State, requested.IsTest, requested.Node).Should().Be((NotificationDeliveryState.Pending, true, "dashboard-node"));
        await lifecycle.RunUntilAsync(() => lifecycle.Delivery(requested.Id).State == NotificationDeliveryState.Sent, "the test delivery was sent", TimeSpan.FromMinutes(1));

        var call = webhook.Calls.Should().ContainSingle().Subject;
        (call.DeliveryId, call.Rule, call.Subject, call.IsTest, call.Attempt).Should().Be((requested.Id, _rule, NotificationDelivery.TestSubject, true, 1));
        var sent = lifecycle.Delivery(requested.Id);
        (sent.Attempts, sent.Node).Should().Be((1, holder.Id));
    }

    [Fact]
    [Trait("Req", "REQ-409")]
    [Trait("Req", "REQ-415")]
    [Trait("Req", "TECH-98")]
    public async Task ATestDeliveryRejectedNotificationMaxAttemptsTimes_IsFailed_LoggedAndCounted_AsAnyDeliveryIs()
    {
        await using var lifecycle = new AlertsLifecycle();
        await using var webhook = LifecycleWebhook.Start(lifecycle.Clock).AnswerWith(500);
        var holder = await lifecycle.StartNodeAsync(Hook(webhook), o => o.NotificationMaxAttempts = 2);

        var requested = (await lifecycle.Store.RequestNotificationTestAsync(_rule, "dashboard-node", Ct))!;
        await lifecycle.RunUntilAsync(() => lifecycle.Delivery(requested.Id).State == NotificationDeliveryState.Failed, "the test delivery failed", TimeSpan.FromMinutes(1));
        await lifecycle.RunAsync(TimeSpan.FromMinutes(15));

        webhook.Calls.Select(c => (c.Attempt, c.IsTest)).Should().Equal((1, true), (2, true));
        lifecycle.Delivery(requested.Id).Attempts.Should().Be(2);
        holder.Logged("NotificationDeliveryFailed").Should().ContainSingle().Which.Value("Rule").Should().Be(_rule);
        holder.Metrics.Sum(_failed, m => Equals(m.Tag("bellhop.notification.rule"), _rule)).Should().Be(1);
    }

    private static Action<BellhopAlertsBuilder> Hook(LifecycleWebhook webhook) => alerts => alerts
        .AddRule(new NotificationRule { Name = _rule, Trigger = NotificationTrigger.DeadLettered, Channel = _channel })
        .AddChannel(new NotificationChannel { Name = _channel, Type = NotificationChannelType.Webhook, Url = webhook.Url });
}
