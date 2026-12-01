using Bellhop.Jobs;
using Bellhop.Notifications;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Bellhop.Tests.Notifications;

/// <summary>
/// How the alerts duty of the lease holder fires the rules that watch dead-lettering for the dead-letters handed to it,
/// on alerts nodes the tests host on one in-memory store and one fake clock. The tests hand the duty its dead-letters
/// directly, as the node's dead-letter path does, while its loops wait for their next pass: the queue is bounded, a pass
/// fires at most 100, a failed write is fired again, and a lost or released lease drops what was queued.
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
    public static TheoryData<string, bool> FailedFirings => new() { { Rule, false }, { CrmRule, true } };

    /// <param name="failing">The rule whose firing fails.</param>
    /// <param name="answerLost">True lands the failing firing's write before it fails, as a write whose answer was lost.</param>
    [Theory]
    [Trait("Req", "REQ-400")]
    [Trait("Req", "INV-400")]
    [Trait("Req", "INV-409")]
    [Trait("Req", "TECH-12")]
    [MemberData(nameof(FailedFirings))]
    public async Task AFiringThatFails_FailsThePass_KeepsTheDeadLetterQueued_AndTheNextPassFiresItAgain_WhereWhatWasWrittenIsADuplicate(string failing, bool answerLost)
    {
        await using var lifecycle = new AlertsLifecycle();
        await using var webhook = LifecycleWebhook.Start(lifecycle.Clock).AnswerWith(500);
        var node = await lifecycle.StartNodeAsync(DeadLetterAlerts.Alerts(webhook, DeadLetterAlerts.DeadLetterRule(), DeadLetterAlerts.DeadLetterRule(CrmRule)));
        var id = new JobId("job-17");
        node.Store.FiringAnswersLost = answerLost;
        node.Store.FailFiring = f => f.Rule == failing ? new IOException("the store dropped the connection") : null;
        node.Duty().DeadLettered(id);

        await lifecycle.RunPassesAsync(1);
        node.Logged("NotificationCheckFailed").Should().ContainSingle().Which.Level.Should().Be(LogLevel.Warning);
        node.Queued().Should().Equal([id], "a dead-letter leaves the queue only once all its firings were written");
        node.Store.FailFiring = null;
        await lifecycle.RunPassesAsync(1);

        node.Logged("NotificationCheckRecovered").Should().ContainSingle();
        node.Queued().Should().BeEmpty();
        lifecycle.Deliveries().Select(d => (d.Rule, d.Subject, Suppressed: d.State == NotificationDeliveryState.Suppressed)).Should().Equal(
            [(CrmRule, id.Value, false), (CrmRule, id.Value, true), (Rule, id.Value, false)],
            "the firing written before the failure is fired again as its duplicate, and the other one is fired once");
    }

    [Fact]
    [Trait("Req", "REQ-400")]
    [Trait("Req", "INV-411")]
    [Trait("Req", "TECH-12")]
    public async Task AFiringTheStoreRefusesForTheLeaseIsGone_EndsTheEvaluation_AndTheNextPassFindsTheLeaseLost_AndFiresNoneOfTheRest()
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
        await lifecycle.RunPassesAsync(1);

        node.Logged("NotificationLeaseLost").Should().ContainSingle();
        (await lifecycle.LeaseAsync()).Should().Match<NotificationLease>(l => l.Node == node.Id && l.Token != lease.Token);
        node.Queued().Should().BeEmpty("the lost lease dropped the dead-letters queued under it");
        node.Store.Firings.Should().HaveCount(2, "the dead-letters queued under the lost lease are not fired under the new one");
        lifecycle.Deliveries().Select(d => d.Subject).Should().Equal(ids[0].Value);
    }

    [Fact]
    [Trait("Req", "REQ-400")]
    [Trait("Req", "INV-411")]
    [Trait("Req", "TECH-12")]
    public async Task ARenewalTheStoreRefuses_DropsTheQueuedDeadLetters_SoTheNewTakeFiresOnlyTheOnesQueuedUnderIt()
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
        node.Queued().Should().BeEmpty();
        node.Store.Firings.Should().BeEmpty();

        node.Duty().DeadLettered(after);
        await lifecycle.RunPassesAsync(1);

        lifecycle.Deliveries().Select(d => (d.Subject, d.Node)).Should().Equal((after.Value, node.Id));
    }

    [Fact]
    [Trait("Req", "REQ-400")]
    [Trait("Req", "REQ-438")]
    public async Task AStop_ReleasesTheLease_AndDropsTheQueuedDeadLetters_AndADeadLetterAfterItIsNotQueued()
    {
        await using var lifecycle = new AlertsLifecycle();
        await using var webhook = LifecycleWebhook.Start(lifecycle.Clock);
        var node = await lifecycle.StartNodeAsync(DeadLetterAlerts.Alerts(webhook));
        var duty = node.Duty();
        var queue = node.Node.Host.Services.GetRequiredService<DeadLetterNotifications>();
        duty.DeadLettered(new JobId("job-1"));
        queue.Peek(10).Should().ContainSingle();

        await lifecycle.StopNodeAsync(node);
        duty.DeadLettered(new JobId("job-2"));

        node.Logged("NotificationLeaseReleased").Should().ContainSingle();
        (await lifecycle.Store.GetNotificationLeaseAsync(Ct)).Should().BeNull();
        queue.Peek(10).Should().BeEmpty("the stop dropped what was queued, and a stopped node holds no lease to queue under");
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
}
