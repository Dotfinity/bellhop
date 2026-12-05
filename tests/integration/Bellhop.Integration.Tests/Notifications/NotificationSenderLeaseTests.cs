using System.Diagnostics;
using Bellhop.Notifications;
using Microsoft.Extensions.Logging;

namespace Bellhop.Tests.Notifications;

/// <summary>
/// Sending and the notification lease: only the holder sends, under the lease's token, so a node that lost the lease
/// changes nothing; a send that hangs delays neither the lease's renewals nor the node's stop; and an attempt is counted
/// before it is sent, so a node that crashes mid-delivery leaves the next holder to send it again, after the backoff and
/// with the same delivery id, within NotificationMaxAttempts.
/// </summary>
public sealed class NotificationSenderLeaseTests
{
    private const string _rule = "dead-letters";
    private const string _channel = "ops-hook";

    private static readonly TimeSpan _poll = NotificationSender.PollInterval;
    private static readonly TimeSpan _lease = TimeSpan.FromSeconds(60);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "INV-411")]
    [Trait("Req", "REQ-412")]
    public async Task WhileAnOutcomeWriteHangsInAStoreThatIgnoresCancellation_TheDutyStillRenewsTheLeaseEvery20Seconds_AndTheDeliveryIsSentOnceTheStoreAnswers()
    {
        await using var lifecycle = new AlertsLifecycle();
        await using var webhook = LifecycleWebhook.Start(lifecycle.Clock);
        var node = await lifecycle.StartNodeAsync(Hook(webhook));
        var answer = new TaskCompletionSource();
        var writing = new TaskCompletionSource();
        node.Store.HoldDeliveryUpdate = u => u.State == NotificationDeliveryState.Sent ? Hold(writing, answer) : Task.CompletedTask;
        try
        {
            var delivery = await lifecycle.CreateDeliveryAsync(_rule);
            await lifecycle.RunUntilHeldAsync(() => writing.Task.IsCompleted, "the delivery was sent and its outcome is being written", _poll);
            var renewalsBefore = node.Waits.WaitsOf(node.Interval).Count;

            await lifecycle.RunAsync(TimeSpan.FromMinutes(1), senders: false);

            var renewals = node.Waits.WaitsOf(node.Interval).Skip(renewalsBefore - 1).ToList();
            renewals.Should().HaveCount(4, "three passes ran in the minute the write hung");
            renewals.Zip(renewals.Skip(1), (earlier, later) => later - earlier).Should().AllBeEquivalentTo(node.Interval);
            (await lifecycle.LeaseAsync()).ExpiresAt.Should().Be(renewals[^1] + _lease, "the last pass renewed the lease");
            node.Logged("NotificationCheckFailed").Should().BeEmpty();

            answer.SetResult();
            await lifecycle.ParkedAsync();
            lifecycle.Delivery(delivery.Id).State.Should().Be(NotificationDeliveryState.Sent, "the lease the write was made under is still held");
        }
        finally
        {
            answer.TrySetResult();
        }
    }

    [Fact]
    [Trait("Req", "REQ-412")]
    [Trait("Req", "REQ-407")]
    [Trait("Req", "INV-411")]
    public async Task AnOutcomeWriteThatHangsInAStoreThatHonoursCancellation_IsGivenUpAfterTheStoreCallLimit_KeepingTheClaimedAttemptAndItsBackoff_AndTheDeliveryIsSentAgainAfterIt()
    {
        await using var lifecycle = new AlertsLifecycle();
        await using var webhook = LifecycleWebhook.Start(lifecycle.Clock);
        var node = await lifecycle.StartNodeAsync(Hook(webhook));
        var writing = new TaskCompletionSource();
        var never = new TaskCompletionSource();
        var held = 0;
        node.Store.DeliveryHoldsHonourCancellation = true;
        node.Store.HoldDeliveryUpdate = u =>
            u.State == NotificationDeliveryState.Sent && Interlocked.Exchange(ref held, 1) == 0 ? Hold(writing, never) : Task.CompletedTask;
        var delivery = await lifecycle.CreateDeliveryAsync(_rule);
        await lifecycle.RunUntilHeldAsync(() => writing.Task.IsCompleted, "the delivery was sent and its outcome is being written", _poll);
        var claimedAt = lifecycle.Now;

        node.SenderHeld = true;
        await lifecycle.RunAsync(NotificationDuty.StoreCallLimit - TimeSpan.FromSeconds(1));
        node.Logged("NotificationDeliveryWriteFailed").Should().BeEmpty("the store call limit has not passed");
        await lifecycle.StepAsync(TimeSpan.FromSeconds(1));
        node.SenderHeld = false;
        await lifecycle.ParkedAsync();

        var write = node.Logged("NotificationDeliveryWriteFailed").Should().ContainSingle().Subject;
        (write.Value("DeliveryId"), write.Value("Write")).Should().Be(((object?)delivery.Id, (object?)"record it as sent after attempt 1"));
        write.Exception.Should().BeAssignableTo<OperationCanceledException>();
        var left = lifecycle.Delivery(delivery.Id);
        (left.State, left.Attempts, left.LastError, left.UpdatedAt).Should().Be((NotificationDeliveryState.Pending, 1, (string?)null, claimedAt), "only the claim landed");
        left.NextAttemptAt.Should().Be(claimedAt + NotificationBackoff.After(1), "the claim set the backoff");

        await lifecycle.RunUntilAsync(() => lifecycle.Delivery(delivery.Id).State == NotificationDeliveryState.Sent, "the delivery was sent again", NotificationBackoff.After(1) + _poll);
        webhook.Calls.Select(c => (c.DeliveryId, c.Attempt)).Should().Equal((delivery.Id, 1), (delivery.Id, 2));
        webhook.Calls.Last().At.Should().BeOnOrAfter(claimedAt + NotificationBackoff.After(1)).And.BeBefore(claimedAt + NotificationBackoff.After(1) + _poll);
        node.Logged("NotificationDeliverySent").Should().ContainSingle().Which.Value("Attempt").Should().Be(2);
    }

    [Fact]
    [Trait("Req", "INV-411")]
    [Trait("Req", "REQ-412")]
    [Trait("Req", "REQ-438")]
    public async Task StoppingTheNodeWhileASendHangs_ReturnsWithoutWaitingForTheChannel_ReleasesTheLease_AndLeavesTheDeliveryPendingWithItsClaimedAttempt()
    {
        await using var lifecycle = new AlertsLifecycle();
        await using var webhook = LifecycleWebhook.Start(lifecycle.Clock);
        webhook.Answer = (_, e) => e.HoldAsync();
        var node = await lifecycle.StartNodeAsync(Hook(webhook));
        var delivery = await lifecycle.CreateDeliveryAsync(_rule);
        await lifecycle.RunUntilHeldAsync(() => webhook.Calls.Count == 1, "the request arrived", _poll);
        var claimedAt = lifecycle.Now;

        var watch = Stopwatch.StartNew();
        await lifecycle.StopNodeAsync(node).WaitAsync(TimeSpan.FromSeconds(15), Ct);
        watch.Stop();

        watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(10), "the stop cancels the send instead of waiting for the channel or the clock");
        await Eventually.Async(() => webhook.Server.ClosedByClient == 1, "the request was given up");
        (await lifecycle.Store.GetNotificationLeaseAsync(Ct)).Should().BeNull("the stopping node released the lease");
        node.Logged("NotificationLeaseReleased").Should().ContainSingle();
        var left = lifecycle.Delivery(delivery.Id);
        (left.State, left.Attempts, left.LastError).Should().Be((NotificationDeliveryState.Pending, 1, (string?)null), "a send the stop cancels records no outcome");
        left.NextAttemptAt.Should().Be(claimedAt + NotificationBackoff.After(1), "the claim set the backoff before the send");
        node.Logs().Where(e => e.EventId.Id is >= 1066 and <= 1069 or 1073).Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "INV-411")]
    [Trait("Req", "REQ-407")]
    [Trait("Req", "REQ-412")]
    public async Task ALeaseLostWhileAnOutcomeIsBeingWritten_LeavesThatWriteChangingNothing_LogsIt_AndTheNewHolderSendsTheDeliveryAgainAfterTheBackoff()
    {
        await using var lifecycle = new AlertsLifecycle();
        await using var webhook = LifecycleWebhook.Start(lifecycle.Clock);
        var a1 = await lifecycle.StartNodeAsync(Hook(webhook));
        var a2 = await lifecycle.StartNodeAsync(Hook(webhook));
        var written = new TaskCompletionSource();
        var writing = new TaskCompletionSource();
        a1.Store.HoldDeliveryUpdate = u => u.State == NotificationDeliveryState.Sent ? Hold(writing, written) : Task.CompletedTask;
        try
        {
            var delivery = await lifecycle.CreateDeliveryAsync(_rule);
            await lifecycle.RunUntilHeldAsync(() => writing.Task.IsCompleted, "a1 sent the delivery and is writing its outcome", _poll);
            var first = webhook.Calls.Single();

            // a1 can no longer renew, so its lease expires and a2 takes it, while a1's outcome write is still on its way.
            a1.Store.NotificationLeaseFailure = new TimeoutException("a1's lease calls time out");
            a1.SenderHeld = true;
            await lifecycle.RunUntilAsync(
                () => lifecycle.Store.GetNotificationLeaseAsync(Ct).Result?.Node == a2.Id && lifecycle.Delivery(delivery.Id).State == NotificationDeliveryState.Sent,
                "a2 took the lease and sent the delivery",
                _lease + TimeSpan.FromMinutes(1));

            written.SetResult();
            await Eventually.Async(() => a1.Logged("NotificationOutcomeUnrecorded").Count == 1, "a1 found its outcome write changed nothing");
            var unrecorded = a1.Logged("NotificationOutcomeUnrecorded").Single();
            (unrecorded.Level, unrecorded.Value("DeliveryId"), unrecorded.Value("Attempt")).Should().Be((LogLevel.Warning, (object?)delivery.Id, (object?)1));
            a1.Store.DeliveryUpdates.Should().Contain(u => u.Update.State == NotificationDeliveryState.Sent && u.Written == null, "the store refused a1's write");

            var sent = lifecycle.Delivery(delivery.Id);
            (sent.State, sent.Attempts, sent.Node).Should().Be((NotificationDeliveryState.Sent, 2, a2.Id));
            webhook.Calls.Select(c => (c.DeliveryId, c.Attempt)).Should().Equal((delivery.Id, 1), (delivery.Id, 2));
            webhook.Calls.Last().At.Should().BeOnOrAfter(first.At + NotificationBackoff.After(1), "a2 waited out the backoff a1's claim set");
            a1.Logged("NotificationDeliverySent").Should().BeEmpty();
            a2.Logged("NotificationDeliverySent").Should().ContainSingle();
        }
        finally
        {
            written.TrySetResult();
        }
    }

    public static TheoryData<bool> Crashes => new() { true, false };

    /// <param name="afterTheSend">True: a1 crashes after the send, before writing its outcome; false: after the claim, before the send.</param>
    [Theory]
    [Trait("Req", "REQ-412")]
    [Trait("Req", "INV-411")]
    [Trait("Req", "REQ-407")]
    [MemberData(nameof(Crashes))]
    public async Task ANodeThatCrashesMidDelivery_LeavesTheAttemptCounted_AndTheNextHolderSendsItOnlyOnceTheBackoffHasPassed_WithTheSameDeliveryId(bool afterTheSend)
    {
        await using var lifecycle = new AlertsLifecycle();
        await using var webhook = LifecycleWebhook.Start(lifecycle.Clock);
        var a1 = await lifecycle.StartNodeAsync(Hook(webhook));
        var a2 = await lifecycle.StartNodeAsync(Hook(webhook));
        var crash = new TaskCompletionSource();
        var reached = new TaskCompletionSource();

        // The third attempt, whose backoff of 8 minutes outlasts the lease's handover.
        if (afterTheSend)
        {
            a1.Store.HoldDeliveryUpdate = u => u.State == NotificationDeliveryState.Sent ? Hold(reached, crash) : Task.CompletedTask;
        }
        else
        {
            a1.Store.AfterDeliveryUpdate = u => u is { State: NotificationDeliveryState.Pending, Attempts: 3, LastError: null } ? Hold(reached, crash) : Task.CompletedTask;
        }

        try
        {
            var delivery = await lifecycle.SetAttemptsAsync((await lifecycle.CreateDeliveryAsync(_rule)).Id, 2);
            await lifecycle.RunUntilHeldAsync(() => reached.Task.IsCompleted, "a1 reached the crash", _poll);
            a1.Store.NotificationFailure = new IOException("a1 crashed");
            crash.SetResult();

            // The failed claim write is logged only if it fails before the stop: a failure the stop has come before is the stop's.
            await Eventually.Async(() => a1.Logged("NotificationDeliveryWriteFailed").Count == 1, "a1 logged its failed write");
            await lifecycle.StopNodeAsync(a1);

            var claimed = lifecycle.Delivery(delivery.Id);
            (claimed.State, claimed.Attempts, claimed.Node).Should().Be((NotificationDeliveryState.Pending, 3, a1.Id), "the claim landed before the crash");
            claimed.NextAttemptAt.Should().Be(claimed.UpdatedAt + TimeSpan.FromMinutes(8));
            webhook.Calls.Should().HaveCount(afterTheSend ? 1 : 0);

            await lifecycle.RunUntilAsync(() => webhook.Calls.Any(c => c.Attempt == 4), "a2 sent the delivery", TimeSpan.FromMinutes(10));

            var resent = webhook.Calls.Last();
            (resent.DeliveryId, resent.Attempt).Should().Be((delivery.Id, 4));
            resent.At.Should().BeOnOrAfter(claimed.NextAttemptAt, "a2 waited out the backoff a1's claim set")
                .And.BeBefore(claimed.NextAttemptAt + _poll);
            (await lifecycle.LeaseAsync()).Node.Should().Be(a2.Id);
            var sent = lifecycle.Delivery(delivery.Id);
            (sent.State, sent.Attempts, sent.Node).Should().Be((NotificationDeliveryState.Sent, 4, a2.Id));
            webhook.Calls.Select(c => c.DeliveryId).Should().AllBeEquivalentTo(delivery.Id, "a receiver dedupes by the delivery id");
            a1.Logged("NotificationDeliveryWriteFailed").Should().ContainSingle();
        }
        finally
        {
            crash.TrySetResult();
        }
    }

    [Fact]
    [Trait("Req", "REQ-412")]
    [Trait("Req", "REQ-415")]
    public async Task ADeliveryWhoseClaimedAttemptsReachedTheMax_IsFailedWithoutBeingSent_AsTheOutcomeOfItsLastAttemptIsUnknown()
    {
        await using var lifecycle = new AlertsLifecycle();
        await using var webhook = LifecycleWebhook.Start(lifecycle.Clock);
        var node = await lifecycle.StartNodeAsync(Hook(webhook), o => o.NotificationMaxAttempts = 3);
        var delivery = await lifecycle.SetAttemptsAsync((await lifecycle.CreateDeliveryAsync(_rule)).Id, 3);

        await lifecycle.RunUntilAsync(() => lifecycle.Delivery(delivery.Id).State == NotificationDeliveryState.Failed, "the delivery failed", _poll);
        await lifecycle.RunAsync(TimeSpan.FromMinutes(15));

        webhook.Calls.Should().BeEmpty();
        var failed = lifecycle.Delivery(delivery.Id);
        failed.Attempts.Should().Be(3, "no attempt was made");
        failed.LastError.Should().StartWith("The outcome of attempt 3 is unknown");
        node.Logged("NotificationDeliveryFailed").Should().ContainSingle().Which.Level.Should().Be(LogLevel.Error);
        node.FailedCount.Should().Be(1);
    }

    [Fact]
    [Trait("Req", "INV-411")]
    [Trait("Req", "REQ-59")]
    public async Task ANodeWithoutTheAlertsRegistration_NeverReadsOrSendsADelivery()
    {
        await using var lifecycle = new AlertsLifecycle();
        await using var webhook = LifecycleWebhook.Start(lifecycle.Clock);
        var lease = (await lifecycle.Store.TakeNotificationLeaseAsync("elsewhere", TimeSpan.FromDays(1), Ct))!;
        var delivery = (await lifecycle.Store.CreateNotificationDeliveryAsync(lease.Token, new NewNotificationDelivery { Rule = _rule, Subject = "job-1" }, Ct))!;
        await using var plain = await JobNode.StartAsync(
            lifecycle.Store,
            worker: true,
            claims: false,
            nodeClock: lifecycle.Clock,
            configure: b => b.Configure(o => o.DestinationAllowlist = [AlertsLifecycle.Loopback]).AddHttpJobs());

        for (var i = 0; i < 3; i++)
        {
            await plain.RunHeartbeatsAsync();
        }

        plain.Store.DueDeliveryReads.Should().Be(0);
        plain.Store.DeliveryUpdates.Should().BeEmpty();
        webhook.Calls.Should().BeEmpty();
        lifecycle.Delivery(delivery.Id).Should().Be(delivery);
    }

    /// <summary>A store call's hold: signals that the call has reached it, and lets the call go on once <paramref name="release"/> ends.</summary>
    private static Task Hold(TaskCompletionSource reached, TaskCompletionSource release)
    {
        reached.TrySetResult();
        return release.Task;
    }

    private static Action<BellhopAlertsBuilder> Hook(LifecycleWebhook webhook) => alerts => alerts
        .AddRule(new NotificationRule { Name = _rule, Trigger = NotificationTrigger.DeadLettered, Channel = _channel })
        .AddChannel(new NotificationChannel { Name = _channel, Type = NotificationChannelType.Webhook, Url = webhook.Url });
}
