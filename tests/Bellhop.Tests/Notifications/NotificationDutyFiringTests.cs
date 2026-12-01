using Bellhop.Jobs;
using Bellhop.Notifications;
using Bellhop.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Bellhop.Tests.Notifications;

/// <summary>
/// How the alerts duty of the lease holder fires the rules that watch dead-lettering for the dead-letters handed to it,
/// on alerts nodes the tests host on one in-memory store and one fake clock. The tests hand the duty its dead-letters
/// directly, as the node's dead-letter path does, while its loops wait for their next pass: the queue is bounded, a pass
/// fires at most 100, a failed write is fired again for the rules not yet written, and what was queued under a lease the
/// node no longer holds is discarded, never fired.
/// </summary>
public sealed class NotificationDutyFiringTests
{
    private const string Rule = DeadLetterAlerts.Rule;
    private const string CrmRule = "crm-dead-letters";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "REQ-400")]
    [Trait("Req", "TECH-12")]
    public async Task MoreThan100QueuedDeadLetters_AreFiredOverSeveralPasses_100APass_InTheOrderTheyCame()
    {
        await using var lifecycle = new AlertsLifecycle();
        await using var webhook = LifecycleWebhook.Start(lifecycle.Clock);
        var node = await lifecycle.StartNodeAsync(DeadLetterAlerts.Alerts(webhook));
        var ids = Ids(250);
        foreach (var id in ids)
        {
            node.Duty().DeadLettered(id);
        }

        node.Queued().Should().Equal(ids);
        var fired = new List<int>();
        for (var pass = 0; pass < 3; pass++)
        {
            await lifecycle.RunPassesAsync(1);
            fired.Add(node.Created().Count);
        }

        fired.Should().Equal([100, 200, 250], "a pass fires the rules for at most 100 dead-letters");
        node.Created().Select(d => d.Subject).Should().Equal(ids.Select(id => id.Value));
        node.Queued().Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "REQ-400")]
    [Trait("Req", "TECH-12")]
    public async Task DeadLettersBeyondTheQueuesCapacity_AreDropped_AndCountedInOneWarningAtTheNextPass_WhileTheQueuedOnesAreAllFired()
    {
        await using var lifecycle = new AlertsLifecycle();
        await using var webhook = LifecycleWebhook.Start(lifecycle.Clock);
        var node = await lifecycle.StartNodeAsync(DeadLetterAlerts.Alerts(webhook));
        var ids = Ids(DeadLetterNotifications.Capacity + 3);
        foreach (var id in ids)
        {
            node.Duty().DeadLettered(id);
        }

        node.Queued().Should().Equal(ids.Take(DeadLetterNotifications.Capacity));
        node.Logged("NotificationDeadLettersDropped").Should().BeEmpty("the drop is logged by the next pass");

        await lifecycle.RunPassesAsync(1);
        var warning = node.Logged("NotificationDeadLettersDropped").Should().ContainSingle().Subject;
        (warning.EventId.Id, warning.Level, warning.Value("Dropped"), warning.Value("Capacity"))
            .Should().Be((1077, LogLevel.Warning, (object?)3, (object?)DeadLetterNotifications.Capacity));
        await lifecycle.RunUntilAsync(() => node.Created().Count == DeadLetterNotifications.Capacity, "every queued dead-letter was fired", TimeSpan.FromMinutes(4));
        await lifecycle.RunPassesAsync(1);

        node.Logged("NotificationDeadLettersDropped").Should().ContainSingle("the count was reset once logged");
        node.Created().Select(d => d.Subject).Should().Equal(ids.Take(DeadLetterNotifications.Capacity).Select(id => id.Value));
        lifecycle.Deliveries().Should().NotContain(d => ids.TakeLast(3).Any(id => id.Value == d.Subject), "the dropped dead-letters get no alert");
    }

    // The rules fire in the order of their names, the crm rule first.
    private static readonly string[] RulesInOrder = [CrmRule, Rule];

    public static TheoryData<string, bool> FailedFirings => new() { { CrmRule, false }, { CrmRule, true }, { Rule, false }, { Rule, true } };

    /// <param name="failing">The rule whose firing fails.</param>
    /// <param name="answerLost">True lands the failing firing's write before it fails, as a write whose answer was lost.</param>
    [Theory]
    [Trait("Req", "REQ-400")]
    [Trait("Req", "INV-400")]
    [Trait("Req", "INV-409")]
    [Trait("Req", "TECH-12")]
    [MemberData(nameof(FailedFirings))]
    public async Task AFiringThatFails_FailsThePass_KeepsTheDeadLetterQueued_AndTheNextPassFiresOnlyTheRulesNotYetWritten_WhereAWriteWhoseAnswerWasLostIsADuplicate(string failing, bool answerLost)
    {
        await using var lifecycle = new AlertsLifecycle();
        await using var webhook = LifecycleWebhook.Start(lifecycle.Clock).AnswerWith(500);
        var node = await lifecycle.StartNodeAsync(DeadLetterAlerts.Alerts(webhook, DeadLetterAlerts.DeadLetterRule(), DeadLetterAlerts.DeadLetterRule(CrmRule)));
        var id = new JobId("job-17");
        var failed = Array.IndexOf(RulesInOrder, failing);
        node.Store.FiringAnswersLost = answerLost;
        node.Store.FailFiring = f => f.Rule == failing ? new IOException("the store dropped the connection") : null;
        node.Duty().DeadLettered(id);

        await lifecycle.RunPassesAsync(1);
        node.Logged("NotificationCheckFailed").Should().ContainSingle().Which.Level.Should().Be(LogLevel.Warning);
        node.Store.Firings.Select(f => f.Firing.Rule).Should().Equal(RulesInOrder[..(failed + 1)], "the failure ended the pass");
        node.Queued().Should().Equal([id], "a dead-letter leaves the queue only once all its firings were written");
        node.Store.FailFiring = null;
        await lifecycle.RunPassesAsync(1);

        node.Logged("NotificationCheckRecovered").Should().ContainSingle();
        node.Queued().Should().BeEmpty();
        node.Store.Firings.Skip(failed + 1).Select(f => f.Firing.Rule).Should().Equal(
            RulesInOrder[failed..], "the retry fires the failed rule and the ones after it, not one written before it");
        List<(string Rule, bool Suppressed)> expected = [.. RulesInOrder.Select(r => (r, false))];
        if (answerLost)
        {
            expected.Insert(failed + 1, (failing, true));
        }

        lifecycle.Deliveries().Should().OnlyContain(d => d.Subject == id.Value);
        lifecycle.Deliveries().Select(d => (d.Rule, Suppressed: d.State == NotificationDeliveryState.Suppressed)).Should().Equal(
            expected,
            answerLost
                ? "the failed write had landed, so writing it again is a duplicate of it"
                : "the failed write never landed, so each rule's firing was written once");
    }

    public static TheoryData<string> FirstDeliveryOutcomes => new() { "sent, its 1-second cooldown over", "failed" };

    /// <param name="outcome">What became of the first rule's delivery before the retry.</param>
    [Theory]
    [Trait("Req", "REQ-400")]
    [Trait("Req", "INV-400")]
    [Trait("Req", "REQ-433")]
    [Trait("Req", "TECH-12")]
    [MemberData(nameof(FirstDeliveryOutcomes))]
    public async Task ARetryAfterTheSecondRulesWriteFailed_WritesOnlyTheSecondRule_SoTheFirstHasOneDeliveryForTheJob_EvenWithItsSubjectCooldownClosed(string outcome)
    {
        var sent = outcome != "failed";
        await using var lifecycle = new AlertsLifecycle();
        await using var webhook = LifecycleWebhook.Start(lifecycle.Clock).AnswerWith(sent ? 200 : 500);
        var node = await lifecycle.StartNodeAsync(
            DeadLetterAlerts.Alerts(webhook, DeadLetterAlerts.DeadLetterRule(), DeadLetterAlerts.DeadLetterRule(CrmRule, sent ? TimeSpan.FromSeconds(1) : null)),
            o => o.NotificationMaxAttempts = 1);
        var id = new JobId("job-17");
        node.Store.FailFiring = f => f.Rule == Rule ? new IOException("the store dropped the connection") : null;
        node.Duty().DeadLettered(id);

        await lifecycle.RunPassesAsync(1);
        node.Store.FailFiring = null;
        var first = lifecycle.DeliveriesFor(id).Should().ContainSingle().Subject;
        first.Rule.Should().Be(CrmRule);
        var closed = sent ? NotificationDeliveryState.Sent : NotificationDeliveryState.Failed;
        await lifecycle.RunUntilAsync(() => lifecycle.Delivery(first.Id).State == closed, $"the first rule's delivery was {closed}", TimeSpan.FromSeconds(10));
        await lifecycle.RunPassesAsync(1);

        lifecycle.DeliveriesFor(id).Where(d => d.Rule == CrmRule).Should().ContainSingle(
            "the first rule was already written for the job, and its subject cooldown, which would have made a repeat a duplicate, has closed")
            .Which.State.Should().Be(closed);
        lifecycle.DeliveriesFor(id).Where(d => d.Rule == Rule).Should().ContainSingle();
        node.Store.Firings.Select(f => (f.Firing.Rule, Written: f.Created is not null)).Should().Equal(
            [(CrmRule, true), (Rule, false), (Rule, true)], "the retry wrote only the rule whose write had failed");
        node.Queued().Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "REQ-400")]
    [Trait("Req", "INV-411")]
    [Trait("Req", "TECH-12")]
    public async Task AFiringTheStoreRefusesForTheLeaseIsGone_EndsTheEvaluation_AndTheNextPassFindsTheLeaseLost_TakesItAgain_AndDiscardsTheRestUnfired()
    {
        await using var lifecycle = new AlertsLifecycle();
        await using var webhook = LifecycleWebhook.Start(lifecycle.Clock);
        var node = await lifecycle.StartNodeAsync(DeadLetterAlerts.Alerts(webhook));
        var lease = await lifecycle.LeaseAsync();
        var ids = Ids(3);
        node.Store.FailFiring = f =>
        {
            if (f.Subject == ids[1].Value)
            {
                lifecycle.Store.ReleaseNotificationLeaseAsync(lease.Token, CancellationToken.None).GetAwaiter().GetResult().Should().BeTrue();
            }

            return null;
        };
        foreach (var id in ids)
        {
            node.Duty().DeadLettered(id);
        }

        var evaluated = node.Logged("NotificationRulesEvaluated").Count;
        await lifecycle.RunPassesAsync(1);

        node.Store.Firings.Select(f => (f.Firing.Subject, Created: f.Created is not null)).Should().Equal(
            [(ids[0].Value, true), (ids[1].Value, false)], "the refused write ended the evaluation");
        node.Logged("NotificationRulesEvaluated").Should().HaveCount(evaluated, "an evaluation that a refused write ended is not logged as done");
        node.Logged("NotificationCheckFailed").Should().BeEmpty("a refusal is not a failure");
        await lifecycle.RunPassesAsync(2);

        node.Logged("NotificationLeaseLost").Should().ContainSingle();
        (await lifecycle.LeaseAsync()).Should().Match<NotificationLease>(l => l.Node == node.Id && l.Token != lease.Token);
        node.Queue().Peek(lease.Token, DeadLetterNotifications.Capacity).Should().BeEmpty("the new take's pass discarded what was queued under the lost lease");
        node.Store.Firings.Should().HaveCount(2, "the dead-letters queued under the lost lease are not fired under the new one");
        lifecycle.Deliveries().Select(d => d.Subject).Should().Equal(ids[0].Value);
    }

    [Fact]
    [Trait("Req", "REQ-400")]
    [Trait("Req", "INV-411")]
    [Trait("Req", "TECH-12")]
    public async Task ARenewalTheStoreRefuses_EndsTheHold_AndTheNewTakesPassDiscardsTheDeadLettersQueuedBefore_FiringOnlyTheOnesQueuedUnderIt()
    {
        await using var lifecycle = new AlertsLifecycle();
        await using var webhook = LifecycleWebhook.Start(lifecycle.Clock);
        var node = await lifecycle.StartNodeAsync(DeadLetterAlerts.Alerts(webhook));
        var lost = await lifecycle.LeaseAsync();
        var (before, after) = (new JobId("job-before"), new JobId("job-after"));
        node.Duty().DeadLettered(before);

        (await lifecycle.Store.ReleaseNotificationLeaseAsync(lost.Token, Ct)).Should().BeTrue("the lease ends under the node, as when another node took it");
        await lifecycle.RunPassesAsync(1);

        node.Logged("NotificationLeaseLost").Should().ContainSingle();
        var taken = await lifecycle.LeaseAsync();
        (taken.Node, taken.Token == lost.Token).Should().Be((node.Id, false), "the node took the free lease again, with a new token");
        node.Queue().Peek(lost.Token, DeadLetterNotifications.Capacity).Should().BeEmpty("the new take's pass discarded what was queued under the lost lease");
        node.Store.Firings.Should().BeEmpty();

        node.Duty().DeadLettered(after);
        await lifecycle.RunPassesAsync(1);

        lifecycle.Deliveries().Select(d => (d.Subject, d.Node)).Should().Equal((after.Value, node.Id));
    }

    [Fact]
    [Trait("Req", "REQ-400")]
    [Trait("Req", "INV-411")]
    [Trait("Req", "TECH-12")]
    public async Task DeadLettersQueuedUnderALeaseTheNodeNoLongerHolds_BeforeAndBehindTheOnesQueuedUnderTheLeaseItTookSince_AreDiscardedWithoutADelivery()
    {
        await using var lifecycle = new AlertsLifecycle();
        await using var webhook = LifecycleWebhook.Start(lifecycle.Clock);
        var node = await lifecycle.StartNodeAsync(DeadLetterAlerts.Alerts(webhook));
        var lost = await RetakeAsync(lifecycle, node);
        var (staleBefore, current1, staleBehind, current2) = (new JobId("stale-1"), new JobId("current-1"), new JobId("stale-2"), new JobId("current-2"));

        // Workers that read the lost lease just before the take queue their dead-letters under it after the take.
        node.Queue().Add(lost.Token, staleBefore);
        node.Duty().DeadLettered(current1);
        node.Queue().Add(lost.Token, staleBehind);
        node.Duty().DeadLettered(current2);
        await lifecycle.RunPassesAsync(2);

        node.Store.Firings.Select(f => f.Firing.Subject).Should().Equal(current1.Value, current2.Value);
        lifecycle.Deliveries().Select(d => d.Subject).Should().Equal(current1.Value, current2.Value);
        node.Queue().Peek(lost.Token, DeadLetterNotifications.Capacity).Should().BeEmpty("the pass discarded what was queued under the lost lease");
        node.Queued().Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "REQ-400")]
    [Trait("Req", "INV-411")]
    [Trait("Req", "TECH-12")]
    public async Task DiscardedDeadLetters_DoNotCountTowardsThe100APass_SoOnePassFiresThe100QueuedUnderTheHeldLease_BehindMoreStaleOnes()
    {
        await using var lifecycle = new AlertsLifecycle();
        await using var webhook = LifecycleWebhook.Start(lifecycle.Clock);
        var node = await lifecycle.StartNodeAsync(DeadLetterAlerts.Alerts(webhook));
        var lost = await RetakeAsync(lifecycle, node);
        var stale = Enumerable.Range(1, 150).Select(i => new JobId($"stale-{i:D3}")).ToList();
        var current = Ids(NotificationDuty.MaxDeadLettersPerPass);
        foreach (var id in stale)
        {
            node.Queue().Add(lost.Token, id);
        }

        foreach (var id in current)
        {
            node.Duty().DeadLettered(id);
        }

        await lifecycle.RunPassesAsync(1);

        node.Created().Select(d => d.Subject).Should().Equal(current.Select(id => id.Value), "one pass fired every dead-letter queued under its lease");
        node.Store.Firings.Should().HaveCount(current.Count, "no stale dead-letter was fired");
        node.Queued().Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "REQ-400")]
    [Trait("Req", "REQ-438")]
    [Trait("Req", "INV-411")]
    public async Task AStop_ReleasesTheLease_AndADeadLetterAfterItIsNotQueued_AndWhatWasQueuedBeforeItIsNeverFired_EvenOnceTheDutyHoldsTheLeaseAgain()
    {
        await using var lifecycle = new AlertsLifecycle();
        await using var webhook = LifecycleWebhook.Start(lifecycle.Clock);
        var node = await lifecycle.StartNodeAsync(DeadLetterAlerts.Alerts(webhook));
        var duty = node.Duty();
        var released = await lifecycle.LeaseAsync();
        var (before, after) = (new JobId("job-1"), new JobId("job-2"));
        duty.DeadLettered(before);

        // The duty is stopped and started as the node's stop and start do, so the same queue outlives the stop.
        await duty.StopAsync(Ct);
        duty.DeadLettered(after);

        node.Logged("NotificationLeaseReleased").Should().ContainSingle();
        (await lifecycle.Store.GetNotificationLeaseAsync(Ct)).Should().BeNull();
        node.Queue().Peek(released.Token, DeadLetterNotifications.Capacity).Should().Equal(
            [before], "the stop leaves the queue as it was, and a stopped duty holds no lease to queue under");

        duty.Start(node.Node.Host.Services.GetRequiredService<IJobStore>());
        await lifecycle.RunPassesAsync(2);

        (await lifecycle.LeaseAsync()).Should().Match<NotificationLease>(l => l.Node == node.Id && l.Token != released.Token);
        node.Queue().Peek(released.Token, DeadLetterNotifications.Capacity).Should().BeEmpty("the new take's pass discarded it");
        node.Store.Firings.Should().BeEmpty();
        lifecycle.Deliveries().Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "REQ-400")]
    [Trait("Req", "INV-409")]
    [Trait("Req", "TECH-12")]
    public async Task EachDeliveryAFiringCreates_IsLoggedAtDebug_WithItsRuleSubjectAndId_AndHowTheStoreDecidedIt()
    {
        await using var lifecycle = new AlertsLifecycle();
        await using var webhook = LifecycleWebhook.Start(lifecycle.Clock);
        var node = await lifecycle.StartNodeAsync(DeadLetterAlerts.Alerts(webhook), o => o.NotificationMaxDeliveriesPerCooldown = 1);
        var (repeated, other) = (new JobId("job-1"), new JobId("job-2"));
        foreach (var id in new[] { repeated, repeated, other })
        {
            node.Duty().DeadLettered(id);
        }

        await lifecycle.RunPassesAsync(1);

        var created = node.Created();
        created.Select(d => (d.Subject, d.State, d.IsCapped)).Should().Equal(
            (repeated.Value, NotificationDeliveryState.Pending, false),
            (repeated.Value, NotificationDeliveryState.Suppressed, false),
            (other.Value, NotificationDeliveryState.Suppressed, true));
        var logged = node.Logged("NotificationDeliveryCreated");
        logged.Should().HaveCount(3).And.OnlyContain(e => e.EventId.Id == 1075 && e.Level == LogLevel.Debug && Equals(e.Value("Rule"), Rule));
        logged.Select(e => (e.Value("Subject"), e.Value("DeliveryId"))).Should().Equal(created.Select(d => ((object?)d.Subject, (object?)d.Id)));
        logged.Select(e => (string)e.Value("Outcome")!).Should().SatisfyRespectively(
            o => o.Should().StartWith("pending"),
            o => o.Should().StartWith("suppressed as a duplicate"),
            o => o.Should().StartWith("suppressed by the rule's cap of 1"));
    }

    private static List<JobId> Ids(int count) => [.. Enumerable.Range(1, count).Select(i => new JobId($"job-{i:D4}"))];

    /// <summary>Ends the node's lease under it, lets a pass find it lost and take it again, and returns the lease it lost.</summary>
    private static async Task<NotificationLease> RetakeAsync(AlertsLifecycle lifecycle, LifecycleNode node)
    {
        var lost = await lifecycle.LeaseAsync();
        (await lifecycle.Store.ReleaseNotificationLeaseAsync(lost.Token, Ct)).Should().BeTrue();
        await lifecycle.RunPassesAsync(1);
        (await lifecycle.LeaseAsync()).Should().Match<NotificationLease>(l => l.Node == node.Id && l.Token != lost.Token, "the node took the lease again");
        return lost;
    }
}
