using Bellhop.Jobs;
using Bellhop.Nodes;
using Bellhop.Notifications;
using Microsoft.Extensions.DependencyInjection;

namespace Bellhop.Tests.Notifications;

/// <summary>
/// Alerts for lost nodes and dead-letters end to end, on alerts nodes and workers the tests host on one in-memory store and one fake clock,
/// sending through a webhook: the last worker going down is reported by a client node with the alerts, a
/// handover after a pause neither repeats nor loses a dead-letter alert, and a dead-letter on a worker node is
/// alerted by an alerts-only node, which learns of it only from the store.
/// </summary>
public sealed class AlertEventScenarioTests
{
    private static readonly TimeSpan _second = TimeSpan.FromSeconds(1);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "SCN-404")]
    [Trait("Req", "REQ-404")]
    [Trait("Req", "REQ-438")]
    [Trait("Req", "REQ-407")]
    [Trait("Req", "TECH-129")]
    public async Task TheOnlyWorkerCrashes_AndAClientNodeWithTheAlertsAndNoWorker_ReportsItLost_WithOneSentDelivery()
    {
        await using var lifecycle = new AlertsLifecycle();
        await using var webhook = LifecycleWebhook.Start(lifecycle.Clock);
        var w1 = JobNode.Create(lifecycle.Store, worker: true, claims: false, nodeClock: lifecycle.Clock);
        await w1.Host.StartAsync(Ct);
        await Eventually.Async(() => w1.Store.HeartbeatCalls >= 1, "w1 sent its first heartbeat");
        var w1Id = w1.Id;
        var rule = new NotificationRule { Name = "nodes", Trigger = NotificationTrigger.NodeLost, Channel = DeadLetterAlerts.Channel };
        var lostAfter = TimeSpan.FromMinutes(2);
        var c1 = await lifecycle.StartNodeAsync(DeadLetterAlerts.Alerts(webhook, rule), o => o.NodeLostAfter = lostAfter, b => b.AddClient());
        (await lifecycle.LeaseAsync()).Node.Should().Be(c1.Id, "c1 takes the notification lease");

        // The crash: w1 sends no more heartbeats, and no record of a clean stop reaches the store.
        w1.Store.StopRecordFailure = new IOException("w1 crashed");
        await w1.DisposeAsync();
        var crashedAt = lifecycle.Now;
        await lifecycle.RunUntilAsync(
            () => lifecycle.Deliveries().Any(d => d.State == NotificationDeliveryState.Sent), "the delivery for w1 was sent", lostAfter + TimeSpan.FromMinutes(1));
        await lifecycle.RunPassesAsync(3);

        var delivery = lifecycle.Deliveries().Should().ContainSingle().Subject;
        (delivery.Rule, delivery.Subject, delivery.State, delivery.Node).Should().Be(("nodes", w1Id, NotificationDeliveryState.Sent, c1.Id));
        (delivery.CreatedAt - crashedAt).Should().BeGreaterThanOrEqualTo(lostAfter - _second, "w1 is lost once NodeLostAfter passed since its last heartbeat");
        webhook.Calls.Should().ContainSingle("the channel accepted the one delivery");
        c1.Node.Host.Services.GetService<BellhopWorker>().Should().BeNull("c1 runs no worker");
    }

    [Fact]
    [Trait("Req", "SCN-406")]
    [Trait("Req", "INV-412")]
    [Trait("Req", "REQ-438")]
    [Trait("Req", "REQ-400")]
    public async Task AfterAHolderPausesPastTheLease_TheNodeThatTakesIt_AlertsTheDeadLetterThatHappenedMeanwhile_AndNotTheOneAlreadyAlerted()
    {
        await using var lifecycle = new AlertsLifecycle();
        await using var webhook = LifecycleWebhook.Start(lifecycle.Clock);
        var a1 = await lifecycle.StartNodeAsync(DeadLetterAlerts.Alerts(webhook));
        var e1 = await EvaluationStore.DeadLetterAsync(lifecycle.Store);
        await lifecycle.RunUntilAsync(() => lifecycle.DeliveriesFor(e1).Count == 1, "a1 created e1's delivery", TimeSpan.FromMinutes(1));

        // a1 pauses: none of its notification calls reach the store, so its lease ends unrenewed.
        a1.Store.NotificationLeaseFailure = new TimeoutException("a1 is paused");
        var expiresAt = (await lifecycle.LeaseAsync()).ExpiresAt;
        await lifecycle.RunUntilAsync(() => lifecycle.Now > expiresAt, "a1's lease ended", TimeSpan.FromMinutes(2));
        (await lifecycle.Store.GetNotificationLeaseAsync(Ct)).Should().BeNull("no node holds the lease");
        var e2 = await EvaluationStore.DeadLetterAsync(lifecycle.Store);
        var a2 = await lifecycle.StartNodeAsync(DeadLetterAlerts.Alerts(webhook));
        await lifecycle.RunUntilAsync(() => lifecycle.DeliveriesFor(e2).Count == 1, "a2 created e2's delivery", TimeSpan.FromMinutes(1));
        a1.Store.NotificationLeaseFailure = null;
        await lifecycle.RunPassesAsync(3);

        (await lifecycle.LeaseAsync()).Node.Should().Be(a2.Id);
        a1.Logged("NotificationLeaseLost").Should().ContainSingle("a1 learns at its renewal that its lease ended");
        lifecycle.Deliveries().Select(d => (d.Subject, d.Node)).Should().Equal([(e1.Value, a1.Id), (e2.Value, a2.Id)], "exactly one delivery for each");
    }

    [Fact]
    [Trait("Req", "REQ-400")]
    [Trait("Req", "INV-412")]
    [Trait("Req", "INV-411")]
    public async Task AJobDeadLetteredOnAWorkerNode_IsAlertedByAnAlertsOnlyNode_ThatLearnsOfItFromTheStore()
    {
        await using var lifecycle = new AlertsLifecycle();
        await using var webhook = LifecycleWebhook.Start(lifecycle.Clock);
        var alerts = await lifecycle.StartNodeAsync(DeadLetterAlerts.Alerts(webhook));
        await using var worker = JobNode.Create(lifecycle.Store, worker: true, nodeClock: lifecycle.Clock, configure: b => b.AddJob<SyncCrm, SyncCrmHandler>());
        await worker.Host.StartAsync(Ct);
        var id = (await worker.Client.EnqueueAsync(new SyncCrm(), new EnqueueOptions { MaxAttempts = 1 }, Ct)).JobId;

        while (lifecycle.Store.Job(id).State != JobState.DeadLettered)
        {
            var waits = worker.Store.WorkWaits;
            await lifecycle.StepAsync(_second);
            await Eventually.Async(
                () => worker.Store.WorkWaits > waits || lifecycle.Store.Job(id).State == JobState.DeadLettered, "the worker's claim loop waits again");
        }

        await lifecycle.RunUntilAsync(
            () => lifecycle.DeliveriesFor(id) is [{ State: NotificationDeliveryState.Sent }], "the dead-letter's delivery was sent", TimeSpan.FromMinutes(1));
        await lifecycle.RunPassesAsync(2);

        var delivery = lifecycle.Deliveries().Should().ContainSingle().Subject;
        (delivery.Rule, delivery.Subject, delivery.Node).Should().Be((DeadLetterAlerts.Rule, id.Value, alerts.Id));
        worker.Host.Services.GetService<NotificationDuty>().Should().BeNull("the worker has no alerts registration");
        worker.Store.Firings.Should().BeEmpty();
    }
}
