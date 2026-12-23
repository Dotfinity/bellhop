using Bellhop.Jobs;
using Bellhop.Notifications;
using Bellhop.Storage.Conformance.Checks;
using Bellhop.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace Bellhop.Tests.Notifications;

/// <summary>
/// The rules that watch dead-lettering, on combined worker and alerts nodes the tests host on one in-memory store and one
/// fake clock: a job this node dead-letters while it holds the notification lease fires each such rule once, with the
/// job's id as the subject, whichever way it was dead-lettered; a failure with attempts left, a rule watching another
/// trigger, a node without the alerts and a node that does not hold the lease create none.
/// </summary>
public sealed class DeadLetterNotificationTests
{
    private const string _rule = DeadLetterAlerts.Rule;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static TheoryData<string> Paths => new() { "attempts exhausted", "permanent failure", "timeout", "lease recovery", "inline" };

    [Theory]
    [Trait("Req", "REQ-400")]
    [Trait("Req", "INV-409")]
    [Trait("Req", "TECH-12")]
    [MemberData(nameof(Paths))]
    public async Task AJobDeadLetteredOnACombinedNodeThatHoldsTheLease_FiresTheRuleOnce_WithTheJobsIdAsSubject_WhicheverWayItWasDeadLettered(string path)
    {
        await using var lifecycle = new AlertsLifecycle();
        await using var webhook = LifecycleWebhook.Start(lifecycle.Clock);
        var node = await lifecycle.StartCombinedAsync(DeadLetterAlerts.Alerts(webhook), observed: true, inline: path == "inline");
        (await lifecycle.LeaseAsync()).Node.Should().Be(node.Id);

        var (id, reason) = await DeadLetterAsync(lifecycle, node, path);
        await lifecycle.RunUntilFiredAsync(id);
        await lifecycle.RunPassesAsync(2);

        lifecycle.Store.History(id)[^1].Should().Match<JobTransition>(t => t.To == JobState.DeadLettered && t.Reason == reason);
        lifecycle.Deliveries().Should().ContainSingle("one rule watches dead-lettering, and one job was dead-lettered");
        var delivery = node.Created().Should().ContainSingle().Subject;
        (delivery.Rule, delivery.Subject, delivery.State, delivery.Node).Should().Be((_rule, id.Value, NotificationDeliveryState.Pending, node.Id));
        (delivery.IsTest, delivery.IsDigest, delivery.IsCapped).Should().Be((false, false, false));
        node.Store.Firings.Should().ContainSingle().Which.Firing.Should().Be(new NotificationFiring
        {
            Rule = _rule,
            Subject = id.Value,
            Cooldown = NotificationRule.DefaultCooldown,
            MaxDeliveriesPerCooldown = 10,
        });
    }

    [Fact]
    [Trait("Req", "REQ-400")]
    [Trait("Req", "TECH-12")]
    public async Task AnAttemptThatFailsWithAttemptsLeft_FiresNoRule_AndTheDeadLetterAtTheLastAttemptFiresItOnce()
    {
        await using var lifecycle = new AlertsLifecycle();
        await using var webhook = LifecycleWebhook.Start(lifecycle.Clock);
        var node = await lifecycle.StartCombinedAsync(DeadLetterAlerts.Alerts(webhook), observed: true);
        var id = await node.EnqueueSyncCrmAsync(options: new EnqueueOptions { MaxAttempts = 2, RetryDelays = [TimeSpan.FromMinutes(5)] });

        await lifecycle.RunClaimsAsync(node);
        await Eventually.Async(() => node.Observer().Failed.Contains(id), "the first attempt failed");
        await lifecycle.RunPassesAsync(3);

        lifecycle.Store.Job(id).State.Should().NotBe(JobState.DeadLettered, "the retry is 5 minutes away");
        lifecycle.Deliveries().Should().BeEmpty("a failure with attempts left is not a dead-letter");
        node.Store.Firings.Should().BeEmpty();

        var retryAt = lifecycle.Store.Job(id).RetryAt!.Value;
        await lifecycle.RunUntilAsync(() => lifecycle.Now >= retryAt, "the retry came due", TimeSpan.FromMinutes(6));
        await lifecycle.RunTwoMoreCallsAsync(() => node.Store.PromoteCalls, "the worker promoted the due retry");
        await lifecycle.DeadLetterAsync(node, id);
        await lifecycle.RunUntilFiredAsync(id);
        await lifecycle.RunPassesAsync(1);

        lifecycle.Store.Job(id).Attempt.Should().Be(2);
        lifecycle.DeliveriesFor(id).Should().ContainSingle();
        node.Created().Should().ContainSingle().Which.State.Should().Be(NotificationDeliveryState.Pending,
            "had the failure fired the rule, this firing would be suppressed as its duplicate");
    }

    [Fact]
    [Trait("Req", "REQ-400")]
    [Trait("Req", "INV-409")]
    public async Task ADeadLetter_FiresEachRuleThatWatchesDeadLettering_EachWithItsOwnDelivery_AndNoRuleWatchingAnotherTrigger()
    {
        await using var lifecycle = new AlertsLifecycle();
        await using var webhook = LifecycleWebhook.Start(lifecycle.Clock);
        var nodeLost = new NotificationRule { Name = "nodes", Trigger = NotificationTrigger.NodeLost, Channel = DeadLetterAlerts.Channel };
        var node = await lifecycle.StartCombinedAsync(
            DeadLetterAlerts.Alerts(webhook, DeadLetterAlerts.DeadLetterRule(), DeadLetterAlerts.DeadLetterRule("crm-dead-letters"), nodeLost),
            observed: true);
        var id = await node.EnqueueSyncCrmAsync();

        await lifecycle.DeadLetterAsync(node, id);
        await lifecycle.RunUntilFiredAsync(id, 2);
        await lifecycle.RunPassesAsync(2);

        lifecycle.Deliveries().Should().HaveCount(2);
        node.Created().Select(d => (d.Rule, d.Subject, d.State)).Should().BeEquivalentTo(
            [(_rule, id.Value, NotificationDeliveryState.Pending), ("crm-dead-letters", id.Value, NotificationDeliveryState.Pending)],
            "each rule has its own cooldowns, so neither suppresses the other's delivery");
        node.Store.Firings.Select(f => f.Firing.Rule).Should().BeEquivalentTo(_rule, "crm-dead-letters");
    }

    [Theory]
    [Trait("Req", "REQ-400")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheRulesFireForADeadLetter_WhetherOrNotTheNodeHasJobEventObservers(bool observed)
    {
        await using var lifecycle = new AlertsLifecycle();
        await using var webhook = LifecycleWebhook.Start(lifecycle.Clock);
        var node = await lifecycle.StartCombinedAsync(DeadLetterAlerts.Alerts(webhook), observed: observed);
        node.Node.Host.Services.GetServices<Bellhop.Events.IJobEvents>().Should().HaveCount(observed ? 1 : 0);
        var id = await node.EnqueueSyncCrmAsync();

        await lifecycle.RunClaimsAsync(node);
        await Eventually.Async(() => node.Logged("JobDeadLettered").Count == 1, "the node dead-lettered the job");
        await lifecycle.RunUntilFiredAsync(id);

        lifecycle.DeliveriesFor(id).Should().ContainSingle();
        node.Created().Should().ContainSingle().Which.State.Should().Be(NotificationDeliveryState.Pending);
        if (observed)
        {
            node.Observer().DeadLettered.Should().Equal(id);
        }
    }

    [Theory]
    [Trait("Req", "REQ-400")]
    [Trait("Req", "INV-411")]
    [Trait("Req", "REQ-59")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AJobDeadLetteredOnANodeWithoutTheAlertsRegistration_IsDeadLetteredAndObservedAsBefore_AndNoRuleIsRead_NorDeliveryCreated(bool rulesConfigured)
    {
        var store = new InMemoryJobStore(new FakeTimeProvider(JobNode.Start));
        var configuration = rulesConfigured
            ? new Dictionary<string, string?>
            {
                ["Bellhop:Notifications:Rules:dead-letters:Trigger"] = "DeadLettered",
                ["Bellhop:Notifications:Rules:dead-letters:Channel"] = "ops",
            }
            : null;
        await using var node = await JobNode.StartAsync(
            store,
            worker: true,
            configuration: configuration,
            configure: b =>
            {
                b.AddJob<SyncCrm, SyncCrmHandler>();
                b.Services.AddSingleton<DeadLetterObserver>();
                b.Services.AddSingleton<Bellhop.Events.IJobEvents>(s => s.GetRequiredService<DeadLetterObserver>());
            });
        var observer = node.Host.Services.GetRequiredService<DeadLetterObserver>();
        var id = (await node.Client.EnqueueAsync(new SyncCrm(), new EnqueueOptions { MaxAttempts = 1 }, Ct)).JobId;

        await node.RunUntilAsync(() => observer.DeadLettered.Contains(id), "the observer heard of the dead-letter");

        store.Job(id).State.Should().Be(JobState.DeadLettered);
        node.Host.Services.GetService<NotificationDuty>().Should().BeNull();
        node.Store.NotificationLeaseCalls.Should().Be(0);
        node.Store.Firings.Should().BeEmpty();
        (await store.AllDeliveriesAsync(Ct)).Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "SCN-405")]
    [Trait("Req", "INV-411")]
    [Trait("Req", "INV-412")]
    [Trait("Req", "REQ-400")]
    [Trait("Req", "TECH-12")]
    public async Task OfTwoCombinedNodes_ADeadLetterOnTheOneWithoutTheLease_IsAlertedOnceByTheHolder_AndTheOtherCreatesNoDelivery()
    {
        await using var lifecycle = new AlertsLifecycle();
        await using var webhook = LifecycleWebhook.Start(lifecycle.Clock);
        var a1 = await lifecycle.StartCombinedAsync(DeadLetterAlerts.Alerts(webhook), queues: ["a1"], observed: true);
        var a2 = await lifecycle.StartCombinedAsync(DeadLetterAlerts.Alerts(webhook), queues: ["a2"], observed: true);
        (await lifecycle.LeaseAsync()).Node.Should().Be(a1.Id, "a1 started first and took the lease");

        // a1's job is enqueued only once a2's is dead-lettered, so the two dead-letters happen in this order.
        var onA2 = await a2.EnqueueSyncCrmAsync(options: new EnqueueOptions { MaxAttempts = 1, Queue = "a2" });
        await lifecycle.DeadLetterAsync(a2, onA2);
        a2.Duty().HeldLease.Should().BeNull("a2 does not hold the lease");
        var onA1 = await a1.EnqueueSyncCrmAsync(options: new EnqueueOptions { MaxAttempts = 1, Queue = "a1" });
        await lifecycle.DeadLetterAsync(a1, onA1);
        await lifecycle.RunUntilFiredAsync(onA2);
        await lifecycle.RunUntilFiredAsync(onA1);
        await lifecycle.RunPassesAsync(3);

        a1.Observer().DeadLettered.Should().Equal(onA1);
        a2.Observer().DeadLettered.Should().Equal(onA2);
        a2.Store.Firings.Should().BeEmpty("a2 evaluated no rule");
        a2.Logged("NotificationDeliveryCreated").Should().BeEmpty();
        a2.Logged("NotificationRulesEvaluated").Should().BeEmpty("only the holder evaluates the rules");
        (await a2.Store.EvaluateNotificationRuleAsync("a-token-a2-was-never-given", EvaluationStore.Evaluation(DeadLetterAlerts.DeadLetterRule()), Ct))
            .Should().BeNull("a write under a lease a2 does not hold is refused");
        lifecycle.Deliveries().Should().OnlyContain(d => d.Node == a1.Id, "only the lease holder creates deliveries");
        lifecycle.DeliveriesFor(onA2).Should().ContainSingle("the holder finds a2's dead-letter in the store and alerts it once");
        lifecycle.DeliveriesFor(onA1).Should().ContainSingle();
        a1.Created().Select(d => (d.Subject, d.State, d.Node)).Should().Equal(
            (onA2.Value, NotificationDeliveryState.Pending, a1.Id), (onA1.Value, NotificationDeliveryState.Pending, a1.Id));
    }

    [Fact]
    [Trait("Req", "SCN-405")]
    [Trait("Req", "INV-411")]
    [Trait("Req", "INV-400")]
    [Trait("Req", "INV-407")]
    [Trait("Req", "TECH-12")]
    public async Task AFiringWrittenUnderALeaseTheNodeNoLongerHolds_OrNeverHeld_IsRefused_AndChangesNeitherTheDeliveriesNorTheCooldowns()
    {
        await using var lifecycle = new AlertsLifecycle();
        await using var webhook = LifecycleWebhook.Start(lifecycle.Clock);
        var a2 = await lifecycle.StartCombinedAsync(DeadLetterAlerts.Alerts(webhook), queues: ["a2"]);
        var a1 = await lifecycle.StartCombinedAsync(DeadLetterAlerts.Alerts(webhook), queues: ["a1"]);
        var lost = await lifecycle.LeaseAsync();
        lost.Node.Should().Be(a2.Id);

        // A long pause of a2's lease calls hands the lease to a1 once it expired.
        a2.Store.NotificationLeaseFailure = new TimeoutException("a2 is paused");
        await lifecycle.RunUntilAsync(() => lifecycle.Store.GetNotificationLeaseAsync(Ct).Result?.Node == a1.Id, "a1 took the lease", TimeSpan.FromMinutes(2));
        var held = await lifecycle.LeaseAsync();
        var before = lifecycle.Deliveries();
        var firing = new NotificationFiring { Rule = _rule, Subject = "job-7", Cooldown = TimeSpan.FromMinutes(10), MaxDeliveriesPerCooldown = 1 };

        foreach (var token in new[] { lost.Token, "a-token-no-node-was-given" })
        {
            (await a2.Store.CreateRuleNotificationDeliveryAsync(token, firing, Ct)).Should().BeNull("the lease is not held under {0}", token);
        }

        lifecycle.Deliveries().Should().Equal(before);
        var created = (await a1.Store.CreateRuleNotificationDeliveryAsync(held.Token, firing, Ct))!;
        (created.State, created.IsCapped).Should().Be(
            (NotificationDeliveryState.Pending, false),
            "the refused writes opened no subject cooldown and counted towards no cap of 1");
        a2.Store.NotificationLeaseFailure = null;
    }

    private static async Task<(JobId Id, JobTransitionReason Reason)> DeadLetterAsync(AlertsLifecycle lifecycle, LifecycleNode node, string path)
    {
        switch (path)
        {
            case "attempts exhausted":
            {
                var id = await node.EnqueueSyncCrmAsync();
                await lifecycle.DeadLetterAsync(node, id);
                return (id, JobTransitionReason.AttemptsExhausted);
            }

            case "permanent failure":
            {
                var id = await node.EnqueueSyncCrmAsync(new SyncCrm(Permanent: true), new EnqueueOptions { MaxAttempts = 3 });
                await lifecycle.DeadLetterAsync(node, id);
                return (id, JobTransitionReason.PermanentFailure);
            }

            case "timeout":
            {
                var timeout = TimeSpan.FromSeconds(5);
                var id = await node.EnqueueSyncCrmAsync(new SyncCrm(Hangs: true), new EnqueueOptions { MaxAttempts = 1, Timeout = timeout });
                await lifecycle.RunClaimsAsync(node);
                var claimedAt = lifecycle.Store.History(id).Single(t => t.Reason == JobTransitionReason.Claimed).At;
                while (lifecycle.Now < claimedAt + timeout)
                {
                    await lifecycle.StepWorkerAsync(node);
                }

                await Eventually.Async(() => node.Observer().DeadLettered.Contains(id), "the job timed out at its last attempt");
                return (id, JobTransitionReason.Timeout);
            }

            case "lease recovery":
            {
                // Claimed at its last attempt by a node that then died, in a queue this node does not drain.
                var (id, _) = await DeadLetters.ClaimedAsync(lifecycle.Store, new NewJob("sync-crm", "{}", "elsewhere", maxAttempts: 1));
                var expiresAt = lifecycle.Store.Job(id).LeaseExpiresAt!.Value;
                await lifecycle.RunUntilAsync(() => lifecycle.Now > expiresAt, "the dead node's lease expired", TimeSpan.FromMinutes(2));
                await lifecycle.RunTwoMoreCallsAsync(() => node.Store.RecoverCalls, "the worker ran lease recovery");
                await Eventually.Async(() => node.Observer().DeadLettered.Contains(id), "lease recovery dead-lettered the job");
                return (id, JobTransitionReason.Interrupted);
            }

            case "inline":
            {
                await FluentActions.Awaiting(() => node.EnqueueSyncCrmAsync(options: new EnqueueOptions { MaxAttempts = 3 }))
                    .Should().ThrowAsync<InvalidOperationException>();
                var id = node.Observer().DeadLettered.Should().ContainSingle("the enqueue call ran the job").Subject;
                return (id, JobTransitionReason.InlineFailure);
            }

            default:
                throw new ArgumentOutOfRangeException(nameof(path), path, "Not a way to dead-letter a job.");
        }
    }
}
