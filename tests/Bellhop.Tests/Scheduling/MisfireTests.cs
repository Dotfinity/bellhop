using Bellhop.Events;
using Bellhop.Jobs;
using Bellhop.Scheduling;
using Bellhop.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using static Bellhop.Tests.Scheduling.ScheduleTesting;

namespace Bellhop.Tests.Scheduling;

/// <summary>
/// What a scheduled trigger does with due instants it reaches late, on a worker node over an in-memory store whose
/// clock the test sets: an instant more than MisfireThreshold late is missed, every other one is on time, and each
/// misfire policy creates, drops, logs and records what it should.
/// </summary>
public sealed class MisfireTests
{
    private const string Hourly = "0 * * * *";

    private const string Job = "hourly-sync";

    // The hourly job of SCN-206: every node down from 01:30 to 05:10.
    private static readonly DateTimeOffset Two = At(2026, 11, 10, 2);

    private static readonly string[] MissLogs = ["RecurringMissCaughtUp", "RecurringMissDropped", "RecurringMissRunAll", "RecurringMissRunAllDropped"];

    [Fact]
    [Trait("Req", "INV-207")]
    [Trait("Req", "SCN-211")]
    [Trait("Req", "REQ-216")]
    [Trait("Req", "REQ-221")]
    public async Task ASlightlyLateTrigger_IsOnTime_SoEveryPolicyCreatesTheOccurrence_AndNothingIsMissed()
    {
        var three = At(2026, 11, 10, 3);
        await using var scheduler = await Schedulers.StartAsync(three.AddMinutes(-1));
        await scheduler.AddAsync("run-once", "0 3 * * *", three, MisfirePolicy.RunOnce);
        await scheduler.AddAsync("skip", "0 3 * * *", three, MisfirePolicy.Skip);
        await scheduler.AddAsync("run-all", "0 3 * * *", three, MisfirePolicy.RunAll, maxRunAll: 2);

        await scheduler.PollAtAsync(three.AddSeconds(2));

        foreach (var name in new[] { "run-once", "skip", "run-all" })
        {
            (await scheduler.OccurrencesAsync(name)).Select(o => (o.ScheduledFor, o.State)).Should().Equal(
                [(three, RecurringOccurrenceState.Started)], $"{name}'s 03:00 instant is on time");
            (await scheduler.RecurringAsync(name))!.NextRunAt.Should().Be(three.AddDays(1));
            MissLogs.Should().AllSatisfy(log => scheduler.Logged(log, name).Should().BeEmpty());
            scheduler.MissedOf(name).Should().BeEmpty();
            (await scheduler.MissesAsync(name)).Should().BeEmpty();
        }
    }

    [Theory]
    [Trait("Req", "REQ-234")]
    [Trait("Req", "INV-207")]
    [Trait("Req", "REQ-218")]
    [InlineData(null, 60, false)]
    [InlineData(null, 61, true)]
    [InlineData("00:00:10", 10, false)]
    [InlineData("00:00:10", 11, true)]
    public async Task AnInstant_IsMissed_OnlyWhenTheTriggerRunsMoreThanMisfireThresholdAfterIt(string? threshold, int secondsLate, bool missed)
    {
        var three = At(2026, 11, 10, 3);
        var configuration = threshold is null ? null : new Dictionary<string, string?> { ["Bellhop:MisfireThreshold"] = threshold };
        await using var scheduler = await Schedulers.StartAsync(three.AddMinutes(-1), configuration: configuration);
        await scheduler.AddAsync(Job, "0 3 * * *", three, MisfirePolicy.Skip);

        await scheduler.PollAtAsync(three.AddSeconds(secondsLate));

        // Skip drops a missed instant and keeps an on-time one, so its occurrences tell the two apart.
        (await scheduler.OccurrencesAsync(Job)).Should().HaveCount(missed ? 0 : 1);
        (await scheduler.MissesAsync(Job)).Should().HaveCount(missed ? 1 : 0);
        scheduler.Logged("RecurringMissDropped", Job).Should().HaveCount(missed ? 1 : 0);
        (await scheduler.RecurringAsync(Job))!.NextRunAt.Should().Be(three.AddDays(1));
    }

    [Fact]
    [Trait("Req", "REQ-234")]
    public async Task MisfireThreshold_Is60SecondsByDefault_AndIsValidatedAtStart()
    {
        using var host = HostingTesting.Build(bellhop => bellhop.AddWorker());
        host.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<BellhopOptions>>().Value.MisfireThreshold
            .Should().Be(TimeSpan.FromSeconds(60));

        foreach (var (value, message) in new[]
        {
            ("00:00:00.5000000", "Bellhop:MisfireThreshold is 00:00:00.5000000; it must be at least 1 second.*"),
            ("2.00:00:00", "Bellhop:MisfireThreshold is 2.00:00:00; it must be at most 1 day.*"),
        })
        {
            using var invalid = HostingTesting.Build(bellhop => bellhop.AddWorker(), new Dictionary<string, string?> { ["Bellhop:MisfireThreshold"] = value });
            await FluentActions.Awaiting(() => invalid.StartAsync(TestContext.Current.CancellationToken))
                .Should().ThrowAsync<Microsoft.Extensions.Options.OptionsValidationException>().WithMessage(message);
        }
    }

    [Fact]
    [Trait("Req", "SCN-206")]
    [Trait("Req", "REQ-217")]
    [Trait("Req", "REQ-220")]
    [Trait("Req", "REQ-242")]
    [Trait("Req", "REQ-169")]
    public async Task RunOnce_CatchesUpOnceAfterDowntime_LogsWhy_RaisesTheEventOnce_AndRecordsTheMiss()
    {
        await using var scheduler = await Schedulers.StartAsync(At(2026, 11, 10, 1, 30));
        await scheduler.AddAsync(Job, Hourly, Two, MisfirePolicy.RunOnce);

        await scheduler.PollAtAsync(At(2026, 11, 10, 5, 10));

        var occurrence = (await scheduler.OccurrencesAsync(Job)).Should().ContainSingle("one catch-up for 02:00 to 05:00").Subject;
        (occurrence.ScheduledFor, occurrence.State).Should().Be((At(2026, 11, 10, 5), RecurringOccurrenceState.Started));
        scheduler.Memory.Job(occurrence.JobId!).State.Should().Be(JobState.Enqueued);
        (await scheduler.RecurringAsync(Job))!.NextRunAt.Should().Be(At(2026, 11, 10, 6));

        var log = scheduler.Logged("RecurringMissCaughtUp", Job).Should().ContainSingle().Subject;
        (log.Level, log.EventId.Id).Should().Be((LogLevel.Warning, 2127));
        (log.Value("MissedCount"), log.Value("FirstMissed"), log.Value("LastMissed"), log.Value("OccurrenceId"), log.Value("OccurrenceState"))
            .Should().Be((4L, Two, At(2026, 11, 10, 5), occurrence.Id, RecurringOccurrenceState.Started));
        log.Message.Should().Contain("more than MisfireThreshold (00:01:00)");

        var miss = (await scheduler.MissesAsync(Job)).Should().ContainSingle("one record per trigger, not one per instant").Subject;
        (miss.FirstMissed, miss.LastMissed, miss.MissedCount, miss.DroppedCount, miss.DroppedBy).Should().Be(
            (Two, At(2026, 11, 10, 5), 4L, 0L, (RecurringMissDropReason?)null));
        miss.Occurrences.Should().Equal(occurrence);
        var raised = scheduler.MissedOf(Job).Should().ContainSingle().Subject;
        (raised.RecurringJobName, raised.Miss, raised.Node).Should().Be((Job, miss, scheduler.Node.Id));
    }

    [Fact]
    [Trait("Req", "REQ-217")]
    [Trait("Req", "REQ-242")]
    public async Task RunOnce_WithTheNewestInstantOnTime_CreatesOneOccurrenceForItThatCoversTheMissedOnes()
    {
        await using var scheduler = await Schedulers.StartAsync(At(2026, 11, 10, 1, 30));
        await scheduler.AddAsync(Job, Hourly, Two, MisfirePolicy.RunOnce);

        await scheduler.PollAtAsync(At(2026, 11, 10, 5, 0, 30));

        var occurrence = (await scheduler.OccurrencesAsync(Job)).Should().ContainSingle("no separate on-time run").Subject;
        occurrence.ScheduledFor.Should().Be(At(2026, 11, 10, 5));
        var miss = (await scheduler.MissesAsync(Job)).Should().ContainSingle().Subject;
        (miss.FirstMissed, miss.LastMissed, miss.MissedCount).Should().Be((Two, At(2026, 11, 10, 4), 3L), "05:00 is on time, so not missed");
        miss.Occurrences.Should().Equal(occurrence);
    }

    [Fact]
    [Trait("Req", "REQ-217")]
    public async Task RunOnce_WithOneMissedInstant_CreatesOneOccurrenceForIt()
    {
        await using var scheduler = await Schedulers.StartAsync(At(2026, 11, 10, 1, 30));
        await scheduler.AddAsync(Job, Hourly, Two, MisfirePolicy.RunOnce);

        await scheduler.PollAtAsync(At(2026, 11, 10, 2, 30));

        (await scheduler.OccurrencesAsync(Job)).Should().ContainSingle().Which.ScheduledFor.Should().Be(Two);
        (await scheduler.MissesAsync(Job)).Should().ContainSingle().Which.MissedCount.Should().Be(1);
        (await scheduler.RecurringAsync(Job))!.NextRunAt.Should().Be(At(2026, 11, 10, 3));
    }

    [Fact]
    [Trait("Req", "REQ-218")]
    [Trait("Req", "REQ-220")]
    [Trait("Req", "REQ-242")]
    public async Task Skip_AfterDowntime_CreatesNothing_DropsTheMissedInstants_AndSaysSo()
    {
        await using var scheduler = await Schedulers.StartAsync(At(2026, 11, 10, 1, 30));
        await scheduler.AddAsync(Job, Hourly, Two, MisfirePolicy.Skip);

        await scheduler.PollAtAsync(At(2026, 11, 10, 5, 10));

        (await scheduler.OccurrencesAsync(Job)).Should().BeEmpty();
        (await scheduler.RecurringAsync(Job))!.NextRunAt.Should().Be(At(2026, 11, 10, 6));
        var log = scheduler.Logged("RecurringMissDropped", Job).Should().ContainSingle().Subject;
        (log.EventId.Id, log.Value("MissedCount"), log.Value("OnTimeCount")).Should().Be((2128, 4L, 0));
        log.Message.Should().Contain("misfire policy Skip dropped them");
        var miss = (await scheduler.MissesAsync(Job)).Should().ContainSingle().Subject;
        (miss.MissedCount, miss.DroppedCount, miss.DroppedBy, miss.Occurrences.Count).Should().Be((4L, 4L, (RecurringMissDropReason?)RecurringMissDropReason.MisfirePolicy, 0));
        scheduler.MissedOf(Job).Should().ContainSingle();
    }

    [Fact]
    [Trait("Req", "REQ-218")]
    [Trait("Req", "INV-207")]
    [Trait("Req", "REQ-242")]
    public async Task Skip_WithTheNewestInstantOnTime_CreatesOnlyItsOccurrence_AndRecordsOnlyTheMissedOnes()
    {
        await using var scheduler = await Schedulers.StartAsync(At(2026, 11, 10, 1, 30));
        await scheduler.AddAsync(Job, Hourly, Two, MisfirePolicy.Skip);

        await scheduler.PollAtAsync(At(2026, 11, 10, 5, 0, 30));

        (await scheduler.OccurrencesAsync(Job)).Select(o => o.ScheduledFor).Should().Equal(At(2026, 11, 10, 5));
        var miss = (await scheduler.MissesAsync(Job)).Should().ContainSingle().Subject;
        (miss.FirstMissed, miss.LastMissed, miss.MissedCount, miss.DroppedCount).Should().Be((Two, At(2026, 11, 10, 4), 3L, 3L));
        miss.Occurrences.Should().BeEmpty("the on-time 05:00 is not in the record");
        (await scheduler.RecurringAsync(Job))!.NextRunAt.Should().Be(At(2026, 11, 10, 6));
    }

    [Fact]
    [Trait("Req", "REQ-219")]
    [Trait("Req", "REQ-220")]
    [Trait("Req", "REQ-242")]
    [Trait("Req", "REQ-222")]
    public async Task RunAll_KeepsTheMostRecentInstantsUpToItsMaximum_OldestFirst_AndLogsTheOlderOnesItDropped()
    {
        await using var scheduler = await Schedulers.StartAsync(At(2026, 11, 10, 1, 30));
        await scheduler.AddAsync(Job, Hourly, Two, MisfirePolicy.RunAll, OverlapPolicy.Skip, maxRunAll: 2);

        await scheduler.PollAtAsync(At(2026, 11, 10, 5, 10));

        var occurrences = await scheduler.OccurrencesAsync(Job);
        occurrences.Select(o => (o.ScheduledFor, o.State, o.SkipReason)).Should().Equal(
            (At(2026, 11, 10, 4), RecurringOccurrenceState.Started, (RecurringOccurrenceSkipReason?)null),
            (At(2026, 11, 10, 5), RecurringOccurrenceState.Skipped, RecurringOccurrenceSkipReason.Overlap));
        var log = scheduler.Logged("RecurringMissRunAllDropped", Job).Should().ContainSingle().Subject;
        (log.EventId.Id, log.Value("CreatedCount"), log.Value("DroppedCount"), log.Value("FirstDropped"), log.Value("LastDropped"))
            .Should().Be((2130, 2, 2L, Two, At(2026, 11, 10, 3)));
        var miss = (await scheduler.MissesAsync(Job)).Should().ContainSingle().Subject;
        (miss.MissedCount, miss.DroppedCount, miss.DroppedBy).Should().Be((4L, 2L, (RecurringMissDropReason?)RecurringMissDropReason.MisfirePolicy));
        miss.Occurrences.Should().Equal(occurrences, "the record says one started and the other was skipped by the overlap policy");
    }

    [Fact]
    [Trait("Req", "REQ-219")]
    [Trait("Req", "INV-207")]
    public async Task RunAll_CountsTheOnTimeInstantTowardItsMaximum()
    {
        await using var scheduler = await Schedulers.StartAsync(At(2026, 11, 10, 1, 30));
        await scheduler.AddAsync(Job, Hourly, Two, MisfirePolicy.RunAll, OverlapPolicy.Allow, maxRunAll: 3);

        await scheduler.PollAtAsync(At(2026, 11, 10, 5, 0, 30));

        (await scheduler.OccurrencesAsync(Job)).Select(o => (o.ScheduledFor, o.State)).Should().Equal(
            (At(2026, 11, 10, 3), RecurringOccurrenceState.Started),
            (At(2026, 11, 10, 4), RecurringOccurrenceState.Started),
            (At(2026, 11, 10, 5), RecurringOccurrenceState.Started));
        var log = scheduler.Logged("RecurringMissRunAllDropped", Job).Should().ContainSingle().Subject;
        (log.Value("DroppedCount"), log.Value("FirstDropped"), log.Value("LastDropped")).Should().Be((1L, Two, Two));
        var miss = (await scheduler.MissesAsync(Job)).Should().ContainSingle().Subject;
        (miss.MissedCount, miss.DroppedCount, miss.Occurrences.Select(o => o.ScheduledFor)).Should().BeEquivalentTo(
            (3L, 1L, new[] { At(2026, 11, 10, 3), At(2026, 11, 10, 4) }), o => o.WithStrictOrdering());
    }

    [Fact]
    [Trait("Req", "REQ-219")]
    public async Task RunAll_WithRoomForEveryMissedInstant_CreatesOneForEach_AndDropsNothing()
    {
        await using var scheduler = await Schedulers.StartAsync(At(2026, 11, 10, 1, 30));
        await scheduler.AddAsync(Job, Hourly, Two, MisfirePolicy.RunAll, OverlapPolicy.Allow, maxRunAll: 5);

        await scheduler.PollAtAsync(At(2026, 11, 10, 5, 10));

        (await scheduler.OccurrencesAsync(Job)).Select(o => o.ScheduledFor).Should().Equal(
            Two, At(2026, 11, 10, 3), At(2026, 11, 10, 4), At(2026, 11, 10, 5));
        scheduler.Logged("RecurringMissRunAllDropped", Job).Should().BeEmpty("nothing was dropped");
        scheduler.Logged("RecurringMissRunAll", Job).Should().ContainSingle().Which.EventId.Id.Should().Be(2129);
        var miss = (await scheduler.MissesAsync(Job)).Should().ContainSingle().Subject;
        (miss.DroppedCount, miss.DroppedBy, miss.Occurrences.Count).Should().Be((0L, (RecurringMissDropReason?)null, 4));
    }

    [Fact]
    [Trait("Req", "REQ-220")]
    [Trait("Req", "REQ-169")]
    public async Task AnObserverThatThrows_IsLogged_AndTheTriggersWriteStands()
    {
        await using var scheduler = await Schedulers.StartAsync(
            At(2026, 11, 10, 1, 30), configure: b => b.Services.AddSingleton<IJobEvents, ThrowingMissObserver>());
        await scheduler.AddAsync(Job, Hourly, Two, MisfirePolicy.RunOnce);

        await scheduler.PollAtAsync(At(2026, 11, 10, 5, 10));

        var failed = scheduler.Logged("RecurringEventObserverFailed", Job).Should().ContainSingle().Subject;
        (failed.Level, failed.EventId.Id, failed.Value("RecurringJobName"), failed.Exception?.Message)
            .Should().Be((LogLevel.Error, 2135, Job, "OnRecurringMissed fails"));
        scheduler.MissedOf(Job).Should().ContainSingle("the other observer is still called");
        (await scheduler.OccurrencesAsync(Job)).Should().ContainSingle();
        (await scheduler.MissesAsync(Job)).Should().ContainSingle();
        (await scheduler.RecurringAsync(Job))!.NextRunAt.Should().Be(At(2026, 11, 10, 6));
    }

    [Fact]
    [Trait("Req", "REQ-217")]
    [Trait("Req", "REQ-218")]
    [Trait("Req", "REQ-219")]
    [Trait("Req", "INV-207")]
    [Trait("Req", "REQ-234")]
    public async Task EveryPolicy_CreatesWhatItShould_ForRandomOutagesAndLateness()
    {
        await RandomCases.ForAllAsync(40, async random =>
        {
            var policy = random.Pick([MisfirePolicy.RunOnce, MisfirePolicy.Skip, MisfirePolicy.RunAll]);
            var max = policy == MisfirePolicy.RunAll ? random.Next(1, 6) : 1;
            var due = random.Next(1, 8);
            var lateness = TimeSpan.FromSeconds(random.Next(0, 3) == 0 ? random.Next(0, 61) : random.Next(61, 3600));
            var newest = Two.AddHours(due - 1);
            var polledAt = newest + lateness;
            var what = $"{policy}({max}), {due} instants due, the newest {lateness} late";
            await using var scheduler = await Schedulers.StartAsync(Two.AddMinutes(-30));
            await scheduler.AddAsync(Job, Hourly, Two, policy, OverlapPolicy.Allow, maxRunAll: max);

            await scheduler.PollAtAsync(polledAt);

            var instants = Enumerable.Range(0, due).Select(i => Two.AddHours(i)).ToList();
            List<DateTimeOffset> onTime = polledAt - newest <= TimeSpan.FromSeconds(60) ? [newest] : [];
            var missed = instants.Except(onTime).ToList();
            IEnumerable<DateTimeOffset> expected = policy switch
            {
                MisfirePolicy.RunOnce => [newest],
                MisfirePolicy.Skip => onTime,
                _ => instants.TakeLast(max),
            };
            (await scheduler.OccurrencesAsync(Job)).Select(o => o.ScheduledFor).Should().Equal(expected, what);
            (await scheduler.RecurringAsync(Job))!.NextRunAt.Should().Be(newest.AddHours(1), $"{what}: the next run is in the future");
            var misses = await scheduler.MissesAsync(Job);
            misses.Should().HaveCount(missed.Count == 0 ? 0 : 1, what);
            if (missed.Count > 0)
            {
                (misses[0].FirstMissed, misses[0].LastMissed, misses[0].MissedCount).Should().Be((missed[0], missed[^1], (long)missed.Count), what);
            }
        });
    }

    public static TheoryData<MisfirePolicy> Policies() => [MisfirePolicy.RunOnce, MisfirePolicy.Skip, MisfirePolicy.RunAll];

    [Theory]
    [Trait("Req", "REQ-234")]
    [Trait("Req", "INV-207")]
    [Trait("Req", "REQ-217")]
    [Trait("Req", "REQ-218")]
    [Trait("Req", "REQ-219")]
    [Trait("Req", "REQ-242")]
    [MemberData(nameof(Policies))]
    public async Task OnAScheduleMoreFrequentThanTheThreshold_OnlyTheNewestDueInstantIsOnTime_AndTheOlderOnesAreMissed(MisfirePolicy policy)
    {
        // Every 10 s, reached 35 s after 02:00: 02:00:30 is 5 s late, and 02:00, 02:00:10 and 02:00:20, though under a
        // minute late, each had a later instant fall due before any trigger ran it.
        await using var scheduler = await Schedulers.StartAsync(Two.AddMinutes(-1));
        await scheduler.AddAsync(Job, "@every 00:00:10", Two, policy, OverlapPolicy.Allow, maxRunAll: policy == MisfirePolicy.RunAll ? 2 : 1);

        await scheduler.PollAtAsync(Two.AddSeconds(35));

        (await scheduler.OccurrencesAsync(Job)).Select(o => o.ScheduledFor).Should().Equal(
            policy == MisfirePolicy.RunAll ? [Two.AddSeconds(20), Two.AddSeconds(30)] : [Two.AddSeconds(30)]);
        var miss = (await scheduler.MissesAsync(Job)).Should().ContainSingle().Subject;
        (miss.FirstMissed, miss.LastMissed, miss.MissedCount).Should().Be((Two, Two.AddSeconds(20), 3L));
        (miss.DroppedCount, miss.Occurrences.Count).Should().Be(policy switch
        {
            MisfirePolicy.RunOnce => (0L, 1),
            MisfirePolicy.Skip => (3L, 0),
            _ => (2L, 1),
        });
        (await scheduler.RecurringAsync(Job))!.NextRunAt.Should().Be(Two.AddSeconds(40));
    }

    [Fact]
    [Trait("Req", "REQ-220")]
    [Trait("Req", "REQ-169")]
    [Trait("Req", "NFR-51")]
    public async Task AStoreAnswerThatBreaksTheContract_AfterTheWriteLanded_IsLogged_AndTheMissIsStillLoggedAndRaised()
    {
        await using var scheduler = await Schedulers.StartAsync(At(2026, 11, 10, 1, 30));
        await scheduler.AddAsync(Job, Hourly, Two, MisfirePolicy.RunOnce);
        scheduler.Node.Store.CorruptRecurringWrite = result =>
            result is { Miss.RecurringJobName: Job } ? new RecurringJobWriteResult(result.Written, [], result.Miss) : result;

        await scheduler.PollAtAsync(At(2026, 11, 10, 5, 10));

        scheduler.Node.Logged("RecurringTriggerFailed").Should().ContainSingle()
            .Which.Exception!.ToString().Should().Contain("Its write landed");
        scheduler.Logged("RecurringMissCaughtUp", Job).Should().ContainSingle();
        scheduler.MissedOf(Job).Should().ContainSingle();
        scheduler.Node.Store.CorruptRecurringWrite = null;
        await scheduler.PollAtAsync(At(2026, 11, 10, 5, 20));
        (await scheduler.OccurrencesAsync(Job)).Should().ContainSingle("the write landed once, and the next run had moved on");
    }

    [Fact]
    [Trait("Req", "REQ-216")]
    [Trait("Req", "NFR-51")]
    public async Task AJobWhoseWriteFails_HoldsBackNoOtherDueJob_AndThePassFailsNamingIt()
    {
        await using var scheduler = await Schedulers.StartAsync(Two.AddMinutes(-1));
        await scheduler.AddAsync("a-first", Hourly, Two);
        await scheduler.AddAsync("b-second", Hourly, Two.AddSeconds(1));
        scheduler.Node.Store.BeforeRecurringWrite = name => name == "a-first" ? throw new TimeoutException("the store did not answer") : Task.CompletedTask;

        await scheduler.PollAtAsync(Two.AddSeconds(5));

        (await scheduler.OccurrencesAsync("b-second")).Should().ContainSingle("the job behind the failing one is triggered");
        (await scheduler.OccurrencesAsync("a-first")).Should().BeEmpty();
        scheduler.Node.Logged("RecurringTriggerFailed").Should().NotBeEmpty().And.AllSatisfy(e => e.Exception!.ToString().Should().Contain("\"a-first\""));
    }

    private sealed class ThrowingMissObserver : IJobEvents
    {
        public Task OnRecurringMissed(RecurringMissedEvent missed, CancellationToken ct) => throw new InvalidOperationException("OnRecurringMissed fails");
    }
}
