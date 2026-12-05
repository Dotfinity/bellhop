using Bellhop.Notifications;
using Bellhop.Scheduling;
using Bellhop.Storage;
using Bellhop.Storage.Conformance;
using static Bellhop.Storage.Conformance.Checks.EvaluationStore;
using static Bellhop.Storage.Conformance.Checks.NotificationConditionStoreChecks;
using static Bellhop.Storage.Conformance.Checks.NotificationEvaluationStoreChecks;

namespace Bellhop.Tests.Notifications;

/// <summary>
/// The in-memory store's evaluation of notification rules: it runs the conformance suite's
/// <see cref="NotificationEvaluationConformance"/>, and here also what only this store can show: the exact edges of
/// every duration a rule reads, and failure rates counted over the jobs' histories, before the first evaluation too.
/// </summary>
[Trait("Req", "TECH-43")]
public sealed class NotificationEvaluationStoreTests : NotificationEvaluationConformance
{
    protected override Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) => Task.FromResult<ConformanceStore>(new InMemoryConformanceStore());

    [Fact]
    [Trait("Req", "INV-412")]
    [Trait("Req", "TECH-31")]
    public async Task AnEventWhoseDeliveryCannotBeCreated_IsNotMarked_SoALaterEvaluationAlertsIt()
    {
        var memory = new InMemoryConformanceStore();
        var s = new ConformanceEvaluationStore(memory);
        memory.Clock.SetUtcNow(DateTimeOffset.MaxValue - TimeSpan.FromDays(10));
        var lease = await s.LeaseAsync();
        await s.StartAsync(lease, DeadLetters());
        var id = await DeadLetterAsync(s.Store);

        // Its cooldown would end past the latest representable time, so the delivery cannot be created.
        var tooLong = DeadLetters() with { Cooldown = NotificationRule.MaxDuration };
        await FluentActions.Awaiting(() => s.Store.EvaluateNotificationRuleAsync(lease.Token, Evaluation(tooLong), Ct))
            .Should().ThrowAsync<ArgumentOutOfRangeException>();
        (await s.DeliveriesAsync()).Should().BeEmpty();

        Subjects(await s.EvaluateAsync(lease, DeadLetters())).Should().Equal([id.Value], "the failed firing left job {0}'s dead-letter unmarked", id);
    }

    [Theory]
    [Trait("Req", "REQ-403")]
    [Trait("Req", "TECH-31")]
    [InlineData(0, false)]
    [InlineData(1, true)]
    public async Task AnOccurrenceStartedLate_IsAlertedOnlyWhenItsLatenessIsMoreThanTheTolerance_ToTheTick(int ticksPastTolerance, bool alerted)
    {
        var memory = new InMemoryConformanceStore();
        var s = new ConformanceEvaluationStore(memory);
        var lease = await s.LeaseAsync();
        var late = Late(TimeSpan.FromMinutes(5));
        await s.StartAsync(lease, late);
        var read = await AddRecurringAsync(s.Store, Recurring("tardy", memory.Clock.GetUtcNow().AddMinutes(1)));
        memory.Clock.SetUtcNow(read.NextRunAt!.Value + late.Tolerance!.Value + TimeSpan.FromTicks(ticksPastTolerance));

        await WriteAsync(s.Store, RecurringJobWrite.Trigger(read, read.NextRunAt.Value.AddHours(1), null, [Occurrence("tardy", read.NextRunAt.Value)], null));

        Subjects(await s.EvaluateAsync(lease, late)).Should().Equal(alerted ? ["tardy"] : []);
    }

    [Theory]
    [Trait("Req", "REQ-403")]
    [Trait("Req", "TECH-31")]
    [InlineData(0, false)]
    [InlineData(1, true)]
    public async Task ANextRunPastDue_FiresAsNotStartedOnlyWhenItIsMoreThanTheToleranceAgo_ToTheTick(int ticksPastTolerance, bool alerted)
    {
        var memory = new InMemoryConformanceStore();
        var s = new ConformanceEvaluationStore(memory);
        var lease = await s.LeaseAsync();
        var late = Late(TimeSpan.FromMinutes(5));
        await s.StartAsync(lease, late);
        var due = memory.Clock.GetUtcNow().AddMinutes(1);
        await AddRecurringAsync(s.Store, Recurring("stuck", due));

        memory.Clock.SetUtcNow(due + late.Tolerance!.Value + TimeSpan.FromTicks(ticksPastTolerance));

        Subjects(await s.EvaluateAsync(lease, late)).Should().Equal(alerted ? ["stuck"] : []);
    }

    [Theory]
    [Trait("Req", "REQ-404")]
    [Trait("Req", "TECH-31")]
    [InlineData(-1, false)]
    [InlineData(0, true)]
    public async Task ANode_IsLostOnceExactlyNodeLostAfterHasPassedSinceItsHeartbeat_ToTheTick(int ticksFromNodeLostAfter, bool lost)
    {
        var memory = new InMemoryConformanceStore();
        var s = new ConformanceEvaluationStore(memory);
        var lease = await s.LeaseAsync();
        var nodeLostAfter = TimeSpan.FromMinutes(5);
        await s.StartAsync(lease, LostNodes(), nodeLostAfter);
        await HeartbeatAsync(s.Store, "w1");
        var beat = memory.Clock.GetUtcNow();

        memory.Clock.SetUtcNow(beat + nodeLostAfter + TimeSpan.FromTicks(ticksFromNodeLostAfter));

        Subjects(await s.EvaluateAsync(lease, LostNodes(), nodeLostAfter: nodeLostAfter)).Should().Equal(lost ? ["w1"] : []);
    }

    [Theory]
    [Trait("Req", "REQ-406")]
    [Trait("Req", "TECH-31")]
    [InlineData(0, false)]
    [InlineData(1, true)]
    public async Task AThrottleKey_IsStarvedOnlyOnceItsJobHasWaitedMoreThanTheTolerance_ToTheTick(int ticksPastTolerance, bool starved)
    {
        var memory = new InMemoryConformanceStore();
        var s = new ConformanceEvaluationStore(memory);
        var lease = await s.LeaseAsync();
        var rule = Starved(TimeSpan.FromMinutes(1));
        await ClaimAsync(s.Store, await CreateAsync(s.Store, Job(concurrencyKey: "k")));
        await CreateAsync(s.Store, Job(concurrencyKey: "k"));
        var enqueuedAt = memory.Clock.GetUtcNow();

        memory.Clock.SetUtcNow(enqueuedAt + rule.Tolerance!.Value + TimeSpan.FromTicks(ticksPastTolerance));

        Subjects(await s.EvaluateAsync(lease, rule)).Should().Equal(starved ? ["k"] : []);
    }

    [Theory]
    [Trait("Req", "REQ-402")]
    [Trait("Req", "TECH-31")]
    [InlineData(0, false)]
    [InlineData(-1, true)]
    public async Task AFailure_CountsTowardsTheRateOnlyWhileItIsLessThanTheWindowOld_ToTheTick(int ticksFromWindow, bool counted)
    {
        var memory = new InMemoryConformanceStore();
        var s = new ConformanceEvaluationStore(memory);
        var lease = await s.LeaseAsync();
        var rule = Rate(0.5, TimeSpan.FromMinutes(10));
        await DeadLetterAsync(s.Store, "edge");
        var failedAt = memory.Clock.GetUtcNow();
        memory.Clock.SetUtcNow(failedAt + TimeSpan.FromMinutes(1));
        await SucceedAsync(s.Store, await CreateAsync(s.Store, Job("edge")));
        await DeadLetterAsync(s.Store, "edge");

        memory.Clock.SetUtcNow(failedAt + rule.Window!.Value + TimeSpan.FromTicks(ticksFromWindow));

        Subjects(await s.EvaluateAsync(lease, rule)).Should().Equal(counted ? ["edge"] : [], "2 failures of 3 are above a half and 1 of 2 is not, so the window's first failure decides");
    }

    [Fact]
    [Trait("Req", "REQ-402")]
    [Trait("Req", "TECH-31")]
    public async Task AFailureRate_CountsTheAttemptsEndedBeforeTheRulesFirstEvaluation_AsTheJobsHistoriesHoldThem()
    {
        var memory = new InMemoryConformanceStore();
        var s = new ConformanceEvaluationStore(memory);
        var lease = await s.LeaseAsync();
        await EndAttemptsAsync(s.Store, "earlier", failed: 2, succeeded: 1);

        Subjects(await s.EvaluateAsync(lease, Rate(0.5, TimeSpan.FromMinutes(30)))).Should().Equal(
            ["earlier"], "this store counts exactly over the jobs' histories, whenever the rule was first evaluated");
    }
}
