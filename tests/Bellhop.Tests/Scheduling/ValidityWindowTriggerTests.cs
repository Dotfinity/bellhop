using Bellhop.Scheduling;
using Bellhop.Storage;
using Microsoft.Extensions.DependencyInjection;
using static Bellhop.Tests.Scheduling.ScheduleTesting;

namespace Bellhop.Tests.Scheduling;

/// <summary>
/// The scheduled trigger of a recurring job with a validity window, on worker nodes over one in-memory store whose clock
/// the test sets (the database clock of TECH-12), with maintenance off: occurrences are created on schedule only for the
/// instants from ActiveFrom to ActiveUntil, while triggering now is not limited.
/// </summary>
public sealed class ValidityWindowTriggerTests
{
    private const string Job = "december-promo";

    private static readonly DateTimeOffset HalfPastSeven = At(2026, 12, 1, 7, 30);
    private static readonly DateTimeOffset Ten = At(2026, 12, 1, 10);
    private static readonly DateTimeOffset One = At(2026, 12, 1, 13);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [Trait("Req", "INV-202")]
    [Trait("Req", "REQ-216")]
    [Trait("Req", "TECH-12")]
    [InlineData(0, 0, 10, 13)]
    [InlineData(-1, 1, 10, 13)]
    [InlineData(1, -1, 11, 12)]
    public async Task AJobWithAWindow_TriggeredOnTimeAtEveryInstant_GetsOccurrencesOnlyForTheInstantsInTheWindow_AndNoNextRunOnceItEnds(
        int fromSeconds, int untilSeconds, int firstHour, int lastHour)
    {
        await using var scheduler = await Schedulers.StartAsync(HalfPastSeven);
        await AddAsync(scheduler, Ten.AddSeconds(fromSeconds), One.AddSeconds(untilSeconds));
        (await scheduler.RecurringAsync(Job))!.NextRunAt.Should().Be(At(2026, 12, 1, firstHour), "before the window, the next run is its first instant");

        for (var hour = 8; hour <= 16; hour++)
        {
            await scheduler.PollAtAsync(At(2026, 12, 1, hour));
        }

        var expected = Enumerable.Range(firstHour, lastHour - firstHour + 1).Select(h => At(2026, 12, 1, h));
        (await scheduler.OccurrencesAsync(Job)).Select(o => o.ScheduledFor).Should().Equal(expected);
        var stored = (await scheduler.RecurringAsync(Job))!;
        (stored.State, stored.NextRunAt).Should().Be((RecurringJobState.Active, (DateTimeOffset?)null), "it stays Active, but is never due again");
        (await scheduler.MissesAsync(Job)).Should().BeEmpty("instants outside the window are not occurrences, so none is missed");
    }

    [Fact]
    [Trait("Req", "REQ-216")]
    [Trait("Req", "INV-202")]
    public async Task AJobWithoutAWindow_TriggeredOnTimeAtEveryInstant_GetsAnOccurrenceForEachOfThem()
    {
        await using var scheduler = await Schedulers.StartAsync(HalfPastSeven);
        await AddAsync(scheduler, null, null);

        for (var hour = 8; hour <= 16; hour++)
        {
            await scheduler.PollAtAsync(At(2026, 12, 1, hour));
        }

        (await scheduler.OccurrencesAsync(Job)).Select(o => o.ScheduledFor).Should().Equal(Enumerable.Range(8, 9).Select(h => At(2026, 12, 1, h)));
        (await scheduler.RecurringAsync(Job))!.NextRunAt.Should().Be(At(2026, 12, 1, 17));
    }

    [Fact]
    [Trait("Req", "INV-202")]
    [Trait("Req", "REQ-216")]
    public async Task SeveralNodesTriggeringAtOnce_CreateOneOccurrenceForEachInstantInTheWindow_AndNoneOutsideIt()
    {
        await using var scheduler = await Schedulers.StartAsync(HalfPastSeven, nodes: 3);
        await AddAsync(scheduler, Ten, One);

        for (var minute = 0; minute <= 9 * 60; minute += 30)
        {
            await scheduler.PollAtAsync(At(2026, 12, 1, 8).AddMinutes(minute));
        }

        (await scheduler.OccurrencesAsync(Job)).Select(o => o.ScheduledFor).Should().Equal(At(2026, 12, 1, 10), At(2026, 12, 1, 11), At(2026, 12, 1, 12), One);
    }

    [Theory]
    [Trait("Req", "INV-202")]
    [Trait("Req", "REQ-217")]
    [Trait("Req", "REQ-218")]
    [InlineData(MisfirePolicy.RunOnce, true)]
    [InlineData(MisfirePolicy.Skip, false)]
    public async Task AnInstantInTheWindow_FoundLateAfterTheWindowEnded_FollowsTheMisfirePolicy_AndNoInstantAfterTheEndIsMissed(MisfirePolicy policy, bool caughtUp)
    {
        await using var scheduler = await Schedulers.StartAsync(HalfPastSeven);
        await AddAsync(scheduler, Ten, One, policy);
        for (var hour = 10; hour <= 12; hour++)
        {
            await scheduler.PollAtAsync(At(2026, 12, 1, hour));
        }

        // 13:00 is in the window and was never triggered on time; 14:00 and 15:00 are after it.
        await scheduler.PollAtAsync(At(2026, 12, 1, 15, 30));

        var occurrences = (await scheduler.OccurrencesAsync(Job)).Select(o => o.ScheduledFor).ToList();
        occurrences.Should().Equal(caughtUp ? [Ten, At(2026, 12, 1, 11), At(2026, 12, 1, 12), One] : [Ten, At(2026, 12, 1, 11), At(2026, 12, 1, 12)]);
        var miss = (await scheduler.MissesAsync(Job)).Should().ContainSingle().Subject;
        (miss.FirstMissed, miss.LastMissed, miss.MissedCount).Should().Be((One, One, 1L), "an instant is judged by its due time, so only 13:00 was due");
        (await scheduler.RecurringAsync(Job))!.NextRunAt.Should().BeNull();
    }

    [Fact]
    [Trait("Req", "REQ-226")]
    [Trait("Req", "INV-202")]
    public async Task TriggeringNow_BeforeTheWindowStartsOrAfterItEnded_StillCreatesTheOccurrence_AndLeavesTheNextRun()
    {
        await using var scheduler = await Schedulers.StartAsync(HalfPastSeven);
        await AddAsync(scheduler, Ten, One);

        var before = await Manager(scheduler).TriggerAsync(Job, ct: Ct);
        (await scheduler.RecurringAsync(Job))!.NextRunAt.Should().Be(Ten);
        scheduler.StoreClock.Now = At(2026, 12, 2, 9);
        var after = await Manager(scheduler).TriggerAsync(Job, ct: Ct);

        (before.State, after.State).Should().Be((RecurringOccurrenceState.Started, RecurringOccurrenceState.Started));
        (await scheduler.OccurrencesAsync(Job)).Should().HaveCount(2, "the window limits only occurrences created on schedule");
        (await scheduler.RecurringAsync(Job))!.NextRunAt.Should().Be(Ten, "a trigger now never moves the next run");
    }

    [Fact]
    [Trait("Req", "INV-202")]
    [Trait("Req", "REQ-227")]
    [Trait("Req", "REQ-212")]
    public async Task AWindowChangedByAnEdit_RecomputesTheNextRunFromNow_DroppingTheOverdueInstant_AndTheOldScheduleIsNotCaughtUp()
    {
        await using var scheduler = await Schedulers.StartAsync(HalfPastSeven);
        await AddAsync(scheduler, null, null);
        scheduler.StoreClock.Now = At(2026, 12, 1, 8, 40);

        var changed = await Manager(scheduler).AddOrUpdateAsync(
            Job, "0 * * * *", new PlainJob("promo", 1), new RecurringJobOptions { OverlapPolicy = OverlapPolicy.Allow, ActiveFrom = At(2026, 12, 1, 12) }, Ct);

        changed.Should().BeFalse("the stored job was updated, not added");
        var stored = (await scheduler.RecurringAsync(Job))!;
        (stored.ActiveFrom, stored.ActiveUntil, stored.NextRunAt).Should().Be((At(2026, 12, 1, 12), (DateTimeOffset?)null, At(2026, 12, 1, 12)));
        var dropped = (await scheduler.MissesAsync(Job)).Should().ContainSingle().Subject;
        (dropped.FirstMissed, dropped.DroppedBy).Should().Be((At(2026, 12, 1, 8), RecurringMissDropReason.ScheduleChange));

        for (var hour = 9; hour <= 12; hour++)
        {
            await scheduler.PollAtAsync(At(2026, 12, 1, hour));
        }

        (await scheduler.OccurrencesAsync(Job)).Select(o => o.ScheduledFor).Should().Equal(At(2026, 12, 1, 12));
    }

    [Fact]
    [Trait("Req", "INV-202")]
    [Trait("Req", "REQ-204")]
    public async Task AnEditThatKeepsTheWindow_LeavesTheNextRun()
    {
        await using var scheduler = await Schedulers.StartAsync(HalfPastSeven);
        await AddAsync(scheduler, Ten, One);

        var edited = await Manager(scheduler).AddOrUpdateAsync(
            Job, "0 * * * *", new PlainJob("promo", 2), new RecurringJobOptions { OverlapPolicy = OverlapPolicy.Allow, ActiveFrom = Ten, ActiveUntil = One }, Ct);

        edited.Should().BeFalse();
        var stored = (await scheduler.RecurringAsync(Job))!;
        (stored.NextRunAt, stored.Payload).Should().Be((Ten, RecurringTesting.PayloadOf(new PlainJob("promo", 2))));
    }

    [Fact]
    [Trait("Req", "INV-202")]
    [Trait("Req", "REQ-203")]
    public async Task AJobDeclaredInCodeWithAWindow_IsStoredWithIt_NextDueAtTheFirstInstantInTheWindow()
    {
        var store = new InMemoryJobStore(new ManualClock(HalfPastSeven));

        await using var node = await JobNode.StartAsync(store, worker: true, claims: false, configure: b => b.AddRecurring<PlainJob>(
            Job, Cron.Hourly(), options: new RecurringJobOptions { ActiveFrom = Ten.ToOffset(TimeSpan.FromHours(1)), ActiveUntil = One }));

        var stored = (await store.RecurringAsync(Job))!;
        (stored.Origin, stored.ActiveFrom, stored.ActiveUntil, stored.NextRunAt).Should().Be((RecurringJobOrigin.Code, (DateTimeOffset?)Ten, (DateTimeOffset?)One, (DateTimeOffset?)Ten));
    }

    [Fact]
    [Trait("Req", "INV-202")]
    [Trait("Req", "REQ-216")]
    public async Task ANextRunStoredBeforeTheWindow_AsANodeOfAnEarlierReleaseWritesIt_CreatesNoOccurrenceBeforeActiveFrom_AndMovesToTheFirstInstantInIt()
    {
        await using var scheduler = await Schedulers.StartAsync(HalfPastSeven);
        await scheduler.Store.AddDirectlyAsync(Stored(nextRunAt: At(2026, 12, 1, 8)));

        await scheduler.PollAtAsync(At(2026, 12, 1, 8));

        (await scheduler.RecurringAsync(Job))!.NextRunAt.Should().Be(Ten, "the trigger only moves the next run into the window");
        (await scheduler.OccurrencesAsync(Job)).Should().BeEmpty();

        await scheduler.PollAtAsync(At(2026, 12, 1, 9));
        await scheduler.PollAtAsync(Ten);

        (await scheduler.OccurrencesAsync(Job)).Select(o => o.ScheduledFor).Should().Equal(Ten);
        (await scheduler.MissesAsync(Job)).Should().BeEmpty("08:00 and 09:00 are not occurrences, so none is missed");
        (await scheduler.RecurringAsync(Job))!.NextRunAt.Should().Be(At(2026, 12, 1, 11));
    }

    [Fact]
    [Trait("Req", "INV-202")]
    [Trait("Req", "REQ-216")]
    public async Task ANextRunStoredAfterTheWindow_IsSetToNone_WithNoOccurrenceAndNoMiss()
    {
        await using var scheduler = await Schedulers.StartAsync(HalfPastSeven);
        await scheduler.Store.AddDirectlyAsync(Stored(nextRunAt: At(2026, 12, 1, 14)));

        await scheduler.PollAtAsync(At(2026, 12, 1, 14, 0, 1));
        await scheduler.PollAtAsync(At(2026, 12, 1, 18));

        var stored = (await scheduler.RecurringAsync(Job))!;
        (stored.State, stored.NextRunAt).Should().Be((RecurringJobState.Active, (DateTimeOffset?)null));
        (await scheduler.OccurrencesAsync(Job)).Should().BeEmpty();
        (await scheduler.MissesAsync(Job)).Should().BeEmpty();
    }

    /// <summary>The hourly job with the window from 10:00 to 13:00, stored with a next run its window does not allow.</summary>
    private static RecurringJobRecord Stored(DateTimeOffset nextRunAt) => new()
    {
        Name = Job,
        Origin = RecurringJobOrigin.Runtime,
        State = RecurringJobState.Active,
        JobName = "PlainJob",
        Schedule = "0 * * * *",
        OverlapPolicy = OverlapPolicy.Allow,
        ActiveFrom = Ten,
        ActiveUntil = One,
        NextRunAt = nextRunAt,
    };

    private static IRecurringJobManager Manager(Schedulers scheduler) => scheduler.Node.Host.Services.GetRequiredService<IRecurringJobManager>();

    /// <summary>Adds the hourly job at runtime, every occurrence allowed to overlap, so each instant's occurrence starts.</summary>
    private static async Task AddAsync(Schedulers scheduler, DateTimeOffset? from, DateTimeOffset? until, MisfirePolicy misfire = MisfirePolicy.RunOnce)
    {
        await Manager(scheduler).AddAsync(
            Job,
            "0 * * * *",
            new PlainJob("promo", 1),
            new RecurringJobOptions { OverlapPolicy = OverlapPolicy.Allow, MisfirePolicy = misfire, ActiveFrom = from, ActiveUntil = until },
            Ct);
    }
}
