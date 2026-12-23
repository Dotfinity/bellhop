using Bellhop.Events;
using Bellhop.Jobs;
using Bellhop.Scheduling;
using Bellhop.Storage.Conformance.Checks;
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
    private const string _hourly = "0 * * * *";

    private const string _job = "hourly-sync";

    private const string _everySecond = "* * * * * *";

    // The hourly job of SCN-206: every node down from 01:30 to 05:10.
    private static readonly DateTimeOffset _two = At(2026, 11, 10, 2);

    private static readonly string[] _missLogs = ["RecurringMissCaughtUp", "RecurringMissDropped", "RecurringMissRunAll", "RecurringMissRunAllDropped"];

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
            _missLogs.Should().AllSatisfy(log => scheduler.Logged(log, name).Should().BeEmpty());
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
        await scheduler.AddAsync(_job, "0 3 * * *", three, MisfirePolicy.Skip);

        await scheduler.PollAtAsync(three.AddSeconds(secondsLate));

        // Skip drops a missed instant and keeps an on-time one, so its occurrences tell the two apart.
        (await scheduler.OccurrencesAsync(_job)).Should().HaveCount(missed ? 0 : 1);
        (await scheduler.MissesAsync(_job)).Should().HaveCount(missed ? 1 : 0);
        scheduler.Logged("RecurringMissDropped", _job).Should().HaveCount(missed ? 1 : 0);
        (await scheduler.RecurringAsync(_job))!.NextRunAt.Should().Be(three.AddDays(1));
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
        await scheduler.AddAsync(_job, _hourly, _two, MisfirePolicy.RunOnce);

        await scheduler.PollAtAsync(At(2026, 11, 10, 5, 10));

        var occurrence = (await scheduler.OccurrencesAsync(_job)).Should().ContainSingle("one catch-up for 02:00 to 05:00").Subject;
        (occurrence.ScheduledFor, occurrence.State).Should().Be((At(2026, 11, 10, 5), RecurringOccurrenceState.Started));
        scheduler.Memory.Job(occurrence.JobId!).State.Should().Be(JobState.Enqueued);
        (await scheduler.RecurringAsync(_job))!.NextRunAt.Should().Be(At(2026, 11, 10, 6));

        var log = scheduler.Logged("RecurringMissCaughtUp", _job).Should().ContainSingle().Subject;
        (log.Level, log.EventId.Id).Should().Be((LogLevel.Warning, 2127));
        (log.Value("MissedCount"), log.Value("FirstMissed"), log.Value("LastMissed"), log.Value("OccurrenceId"), log.Value("OccurrenceState"))
            .Should().Be((4L, _two, At(2026, 11, 10, 5), occurrence.Id, RecurringOccurrenceState.Started));
        log.Value("LateBy").Should().Be(TimeSpan.FromMinutes(10), "the trigger ran at 05:10, 10 minutes after the last missed instant");
        log.Message.Should().Contain("more than MisfireThreshold (00:01:00)");

        var miss = (await scheduler.MissesAsync(_job)).Should().ContainSingle("one record per trigger, not one per instant").Subject;
        (miss.FirstMissed, miss.LastMissed, miss.MissedCount, miss.DroppedCount, miss.DroppedBy).Should().Be(
            (_two, At(2026, 11, 10, 5), 4L, 0L, (RecurringMissDropReason?)null));
        miss.Occurrences.Should().Equal(occurrence);
        var raised = scheduler.MissedOf(_job).Should().ContainSingle().Subject;
        (raised.RecurringJobName, raised.Miss, raised.Node).Should().Be((_job, miss, scheduler.Node.Id));
    }

    [Fact]
    [Trait("Req", "REQ-220")]
    [Trait("Req", "NFR-51")]
    public async Task TheCaughtUpWarning_StatesHowLateTheTriggerRanAfterTheLastMissedInstant()
    {
        await using var scheduler = await Schedulers.StartAsync(_two.AddMinutes(-1));
        await scheduler.AddAsync(_job, _hourly, _two, MisfirePolicy.RunOnce);

        await scheduler.PollAtAsync(_two.AddMinutes(3));

        var log = scheduler.Logged("RecurringMissCaughtUp", _job).Should().ContainSingle().Subject;
        (log.EventId.Id, log.Value("LastMissed"), log.Value("LateBy"), log.Value("MisfireThreshold"))
            .Should().Be((2127, _two, TimeSpan.FromMinutes(3), TimeSpan.FromSeconds(60)));
        log.Message.Should().Contain("ran 00:03:00 after the last of them, more than MisfireThreshold (00:01:00)");
    }

    [Fact]
    [Trait("Req", "REQ-217")]
    [Trait("Req", "REQ-242")]
    public async Task RunOnce_WithTheNewestInstantOnTime_CreatesOneOccurrenceForItThatCoversTheMissedOnes()
    {
        await using var scheduler = await Schedulers.StartAsync(At(2026, 11, 10, 1, 30));
        await scheduler.AddAsync(_job, _hourly, _two, MisfirePolicy.RunOnce);

        await scheduler.PollAtAsync(At(2026, 11, 10, 5, 0, 30));

        var occurrence = (await scheduler.OccurrencesAsync(_job)).Should().ContainSingle("no separate on-time run").Subject;
        occurrence.ScheduledFor.Should().Be(At(2026, 11, 10, 5));
        var miss = (await scheduler.MissesAsync(_job)).Should().ContainSingle().Subject;
        (miss.FirstMissed, miss.LastMissed, miss.MissedCount).Should().Be((_two, At(2026, 11, 10, 4), 3L), "05:00 is on time, so not missed");
        miss.Occurrences.Should().Equal(occurrence);
    }

    [Fact]
    [Trait("Req", "REQ-217")]
    public async Task RunOnce_WithOneMissedInstant_CreatesOneOccurrenceForIt()
    {
        await using var scheduler = await Schedulers.StartAsync(At(2026, 11, 10, 1, 30));
        await scheduler.AddAsync(_job, _hourly, _two, MisfirePolicy.RunOnce);

        await scheduler.PollAtAsync(At(2026, 11, 10, 2, 30));

        (await scheduler.OccurrencesAsync(_job)).Should().ContainSingle().Which.ScheduledFor.Should().Be(_two);
        (await scheduler.MissesAsync(_job)).Should().ContainSingle().Which.MissedCount.Should().Be(1);
        (await scheduler.RecurringAsync(_job))!.NextRunAt.Should().Be(At(2026, 11, 10, 3));
    }

    [Fact]
    [Trait("Req", "REQ-218")]
    [Trait("Req", "REQ-220")]
    [Trait("Req", "REQ-242")]
    public async Task Skip_AfterDowntime_CreatesNothing_DropsTheMissedInstants_AndSaysSo()
    {
        await using var scheduler = await Schedulers.StartAsync(At(2026, 11, 10, 1, 30));
        await scheduler.AddAsync(_job, _hourly, _two, MisfirePolicy.Skip);

        await scheduler.PollAtAsync(At(2026, 11, 10, 5, 10));

        (await scheduler.OccurrencesAsync(_job)).Should().BeEmpty();
        (await scheduler.RecurringAsync(_job))!.NextRunAt.Should().Be(At(2026, 11, 10, 6));
        var log = scheduler.Logged("RecurringMissDropped", _job).Should().ContainSingle().Subject;
        (log.EventId.Id, log.Value("MissedCount"), log.Value("OnTimeCount"), log.Value("LateBy")).Should().Be((2128, 4L, 0, TimeSpan.FromMinutes(10)));
        log.Message.Should().Contain("misfire policy Skip dropped them");
        var miss = (await scheduler.MissesAsync(_job)).Should().ContainSingle().Subject;
        (miss.MissedCount, miss.DroppedCount, miss.DroppedBy, miss.Occurrences.Count).Should().Be((4L, 4L, (RecurringMissDropReason?)RecurringMissDropReason.MisfirePolicy, 0));
        scheduler.MissedOf(_job).Should().ContainSingle();
    }

    [Fact]
    [Trait("Req", "REQ-218")]
    [Trait("Req", "INV-207")]
    [Trait("Req", "REQ-242")]
    public async Task Skip_WithTheNewestInstantOnTime_CreatesOnlyItsOccurrence_AndRecordsOnlyTheMissedOnes()
    {
        await using var scheduler = await Schedulers.StartAsync(At(2026, 11, 10, 1, 30));
        await scheduler.AddAsync(_job, _hourly, _two, MisfirePolicy.Skip);

        await scheduler.PollAtAsync(At(2026, 11, 10, 5, 0, 30));

        (await scheduler.OccurrencesAsync(_job)).Select(o => o.ScheduledFor).Should().Equal(At(2026, 11, 10, 5));
        var miss = (await scheduler.MissesAsync(_job)).Should().ContainSingle().Subject;
        (miss.FirstMissed, miss.LastMissed, miss.MissedCount, miss.DroppedCount).Should().Be((_two, At(2026, 11, 10, 4), 3L, 3L));
        miss.Occurrences.Should().BeEmpty("the on-time 05:00 is not in the record");
        (await scheduler.RecurringAsync(_job))!.NextRunAt.Should().Be(At(2026, 11, 10, 6));
    }

    [Fact]
    [Trait("Req", "REQ-219")]
    [Trait("Req", "REQ-220")]
    [Trait("Req", "REQ-242")]
    [Trait("Req", "REQ-222")]
    public async Task RunAll_KeepsTheMostRecentInstantsUpToItsMaximum_OldestFirst_AndLogsTheOlderOnesItDropped()
    {
        await using var scheduler = await Schedulers.StartAsync(At(2026, 11, 10, 1, 30));
        await scheduler.AddAsync(_job, _hourly, _two, MisfirePolicy.RunAll, OverlapPolicy.Skip, maxRunAll: 2);

        await scheduler.PollAtAsync(At(2026, 11, 10, 5, 10));

        var occurrences = await scheduler.OccurrencesAsync(_job);
        occurrences.Select(o => (o.ScheduledFor, o.State, o.SkipReason)).Should().Equal(
            (At(2026, 11, 10, 4), RecurringOccurrenceState.Started, (RecurringOccurrenceSkipReason?)null),
            (At(2026, 11, 10, 5), RecurringOccurrenceState.Skipped, RecurringOccurrenceSkipReason.Overlap));
        var log = scheduler.Logged("RecurringMissRunAllDropped", _job).Should().ContainSingle().Subject;
        (log.EventId.Id, log.Value("CreatedCount"), log.Value("DroppedCount"), log.Value("FirstDropped"), log.Value("LastDropped"))
            .Should().Be((2130, 2, 2L, _two, At(2026, 11, 10, 3)));
        log.Value("LateBy").Should().Be(TimeSpan.FromMinutes(10), "05:00, the last missed instant, is kept, and the trigger ran at 05:10");
        var miss = (await scheduler.MissesAsync(_job)).Should().ContainSingle().Subject;
        (miss.MissedCount, miss.DroppedCount, miss.DroppedBy).Should().Be((4L, 2L, (RecurringMissDropReason?)RecurringMissDropReason.MisfirePolicy));
        miss.Occurrences.Should().Equal(occurrences, "the record says one started and the other was skipped by the overlap policy");
    }

    [Fact]
    [Trait("Req", "REQ-219")]
    [Trait("Req", "INV-207")]
    public async Task RunAll_CountsTheOnTimeInstantTowardItsMaximum()
    {
        await using var scheduler = await Schedulers.StartAsync(At(2026, 11, 10, 1, 30));
        await scheduler.AddAsync(_job, _hourly, _two, MisfirePolicy.RunAll, OverlapPolicy.Allow, maxRunAll: 3);

        await scheduler.PollAtAsync(At(2026, 11, 10, 5, 0, 30));

        (await scheduler.OccurrencesAsync(_job)).Select(o => (o.ScheduledFor, o.State)).Should().Equal(
            (At(2026, 11, 10, 3), RecurringOccurrenceState.Started),
            (At(2026, 11, 10, 4), RecurringOccurrenceState.Started),
            (At(2026, 11, 10, 5), RecurringOccurrenceState.Started));
        var log = scheduler.Logged("RecurringMissRunAllDropped", _job).Should().ContainSingle().Subject;
        (log.Value("DroppedCount"), log.Value("FirstDropped"), log.Value("LastDropped")).Should().Be((1L, _two, _two));
        log.Value("LateBy").Should().Be(new TimeSpan(1, 0, 30), "04:00 is the last missed instant, and the on-time 05:00 does not count");
        var miss = (await scheduler.MissesAsync(_job)).Should().ContainSingle().Subject;
        (miss.MissedCount, miss.DroppedCount, miss.Occurrences.Select(o => o.ScheduledFor)).Should().BeEquivalentTo(
            (3L, 1L, new[] { At(2026, 11, 10, 3), At(2026, 11, 10, 4) }), o => o.WithStrictOrdering());
    }

    [Fact]
    [Trait("Req", "REQ-219")]
    public async Task RunAll_WithRoomForEveryMissedInstant_CreatesOneForEach_AndDropsNothing()
    {
        await using var scheduler = await Schedulers.StartAsync(At(2026, 11, 10, 1, 30));
        await scheduler.AddAsync(_job, _hourly, _two, MisfirePolicy.RunAll, OverlapPolicy.Allow, maxRunAll: 5);

        await scheduler.PollAtAsync(At(2026, 11, 10, 5, 10));

        (await scheduler.OccurrencesAsync(_job)).Select(o => o.ScheduledFor).Should().Equal(
            _two, At(2026, 11, 10, 3), At(2026, 11, 10, 4), At(2026, 11, 10, 5));
        scheduler.Logged("RecurringMissRunAllDropped", _job).Should().BeEmpty("nothing was dropped");
        var log = scheduler.Logged("RecurringMissRunAll", _job).Should().ContainSingle().Subject;
        (log.EventId.Id, log.Value("LateBy")).Should().Be((2129, TimeSpan.FromMinutes(10)));
        var miss = (await scheduler.MissesAsync(_job)).Should().ContainSingle().Subject;
        (miss.DroppedCount, miss.DroppedBy, miss.Occurrences.Count).Should().Be((0L, (RecurringMissDropReason?)null, 4));
    }

    [Fact]
    [Trait("Req", "REQ-220")]
    [Trait("Req", "REQ-169")]
    public async Task AnObserverThatThrows_IsLogged_AndTheTriggersWriteStands()
    {
        await using var scheduler = await Schedulers.StartAsync(
            At(2026, 11, 10, 1, 30), configure: b => b.Services.AddSingleton<IJobEvents, ThrowingMissObserver>());
        await scheduler.AddAsync(_job, _hourly, _two, MisfirePolicy.RunOnce);

        await scheduler.PollAtAsync(At(2026, 11, 10, 5, 10));

        var failed = scheduler.Logged("RecurringEventObserverFailed", _job).Should().ContainSingle().Subject;
        (failed.Level, failed.EventId.Id, failed.Value("RecurringJobName"), failed.Exception?.Message)
            .Should().Be((LogLevel.Error, 2135, _job, "OnRecurringMissed fails"));
        scheduler.MissedOf(_job).Should().ContainSingle("the other observer is still called");
        (await scheduler.OccurrencesAsync(_job)).Should().ContainSingle();
        (await scheduler.MissesAsync(_job)).Should().ContainSingle();
        (await scheduler.RecurringAsync(_job))!.NextRunAt.Should().Be(At(2026, 11, 10, 6));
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
            var newest = _two.AddHours(due - 1);
            var polledAt = newest + lateness;
            var what = $"{policy}({max}), {due} instants due, the newest {lateness} late";
            await using var scheduler = await Schedulers.StartAsync(_two.AddMinutes(-30));
            await scheduler.AddAsync(_job, _hourly, _two, policy, OverlapPolicy.Allow, maxRunAll: max);

            await scheduler.PollAtAsync(polledAt);

            var instants = Enumerable.Range(0, due).Select(i => _two.AddHours(i)).ToList();
            List<DateTimeOffset> onTime = polledAt - newest <= TimeSpan.FromSeconds(60) ? [newest] : [];
            var missed = instants.Except(onTime).ToList();
            IEnumerable<DateTimeOffset> expected = policy switch
            {
                MisfirePolicy.RunOnce => [newest],
                MisfirePolicy.Skip => onTime,
                _ => instants.TakeLast(max),
            };
            (await scheduler.OccurrencesAsync(_job)).Select(o => o.ScheduledFor).Should().Equal(expected, what);
            (await scheduler.RecurringAsync(_job))!.NextRunAt.Should().Be(newest.AddHours(1), $"{what}: the next run is in the future");
            var misses = await scheduler.MissesAsync(_job);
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
    public async Task OnAScheduleMoreFrequentThanTheThreshold_EveryDueInstantWithinTheThresholdIsOnTime_AndNoneIsMissed(MisfirePolicy policy)
    {
        // Every 10 s, reached 35 s after 02:00: 02:00 to 02:00:30 are each under a minute late, so each is on time,
        // though later instants fell due after it before any trigger ran.
        await using var scheduler = await Schedulers.StartAsync(_two.AddMinutes(-1));
        await scheduler.AddAsync(_job, "@every 00:00:10", _two, policy, OverlapPolicy.Allow, maxRunAll: policy == MisfirePolicy.RunAll ? 2 : 1);

        await scheduler.PollAtAsync(_two.AddSeconds(35));

        (await scheduler.OccurrencesAsync(_job)).Select(o => o.ScheduledFor).Should().Equal(
            [_two, _two.AddSeconds(10), _two.AddSeconds(20), _two.AddSeconds(30)], "RunAll's maximum of 2 holds back no on-time instant");
        (await scheduler.MissesAsync(_job)).Should().BeEmpty();
        scheduler.MissedOf(_job).Should().BeEmpty();
        _missLogs.Should().AllSatisfy(log => scheduler.Logged(log, _job).Should().BeEmpty());
        (await scheduler.RecurringAsync(_job))!.NextRunAt.Should().Be(_two.AddSeconds(40));
    }

    public static TheoryData<MisfirePolicy, int, int> PoliciesAndDueCounts() => new()
    {
        { MisfirePolicy.RunOnce, 1, 2 },
        { MisfirePolicy.RunOnce, 1, 3 },
        { MisfirePolicy.Skip, 1, 2 },
        { MisfirePolicy.Skip, 1, 3 },
        { MisfirePolicy.RunAll, 1, 2 },
        { MisfirePolicy.RunAll, 1, 3 },
        { MisfirePolicy.RunAll, 5, 2 },
        { MisfirePolicy.RunAll, 5, 3 },
    };

    [Theory]
    [Trait("Req", "REQ-234")]
    [Trait("Req", "INV-207")]
    [Trait("Req", "REQ-217")]
    [Trait("Req", "REQ-218")]
    [Trait("Req", "REQ-219")]
    [Trait("Req", "REQ-242")]
    [MemberData(nameof(PoliciesAndDueCounts))]
    public async Task OnAOneSecondSchedule_APassThatFindsSeveralInstantsDueWithinTheThreshold_CreatesOneOccurrenceForEach_AndMissesNone(
        MisfirePolicy policy, int max, int dueCount)
    {
        // A pass that came a little over a second after the last, as a trigger paced by PollInterval sometimes does.
        await using var scheduler = await Schedulers.StartAsync(_two.AddMinutes(-1));
        await scheduler.AddAsync(_job, _everySecond, _two, policy, OverlapPolicy.Allow, maxRunAll: max);

        await scheduler.PollAtAsync(_two.AddSeconds(dueCount - 0.5));

        (await scheduler.OccurrencesAsync(_job)).Select(o => o.ScheduledFor).Should().Equal(Seconds(0, dueCount - 1), "each instant is under a second late");
        (await scheduler.RecurringAsync(_job))!.NextRunAt.Should().Be(_two.AddSeconds(dueCount));
        (await scheduler.MissesAsync(_job)).Should().BeEmpty();
        scheduler.MissedOf(_job).Should().BeEmpty();
        _missLogs.Should().AllSatisfy(log => scheduler.Logged(log, _job).Should().BeEmpty());
    }

    public static TheoryData<MisfirePolicy, int> PoliciesAndMaximums() => new()
    {
        { MisfirePolicy.RunOnce, 1 },
        { MisfirePolicy.Skip, 1 },
        { MisfirePolicy.RunAll, 1 },
        { MisfirePolicy.RunAll, 5 },
        { MisfirePolicy.RunAll, 6 },
        { MisfirePolicy.RunAll, 8 },
    };

    [Theory]
    [Trait("Req", "REQ-234")]
    [Trait("Req", "INV-207")]
    [Trait("Req", "REQ-217")]
    [Trait("Req", "REQ-218")]
    [Trait("Req", "REQ-219")]
    [Trait("Req", "REQ-220")]
    [Trait("Req", "REQ-242")]
    [MemberData(nameof(PoliciesAndMaximums))]
    public async Task OnAOneSecondSchedule_WithLateAndOnTimeInstantsDue_EachOnTimeOneGetsItsOccurrence_AndThePolicyHandlesOnlyTheLateOnes(
        MisfirePolicy policy, int max)
    {
        // MisfireThreshold 5 s, reached at 02:00:07.5: 02:00:00 to 02:00:02 are late, 02:00:03 to 02:00:07 on time. RunAll
        // keeps the most recent late instants that fit in its maximum with the five on-time ones.
        await using var scheduler = await Schedulers.StartAsync(
            _two.AddMinutes(-1), configuration: new Dictionary<string, string?> { ["Bellhop:MisfireThreshold"] = "00:00:05" });
        await scheduler.AddAsync(_job, _everySecond, _two, policy, OverlapPolicy.Allow, maxRunAll: max);

        await scheduler.PollAtAsync(_two.AddSeconds(7.5));

        var (late, onTime) = (Seconds(0, 2), Seconds(3, 7));
        DateTimeOffset[] keptLate = policy == MisfirePolicy.RunAll ? [.. late.TakeLast(Math.Max(0, max - onTime.Length))] : [];
        var dropped = policy == MisfirePolicy.RunOnce ? 0 : late.Length - keptLate.Length;
        var occurrences = await scheduler.OccurrencesAsync(_job);
        occurrences.Select(o => o.ScheduledFor).Should().Equal([.. keptLate, .. onTime], "every on-time instant gets its occurrence");
        (await scheduler.RecurringAsync(_job))!.NextRunAt.Should().Be(_two.AddSeconds(8));

        var miss = (await scheduler.MissesAsync(_job)).Should().ContainSingle().Subject;
        (miss.FirstMissed, miss.LastMissed, miss.MissedCount, miss.DroppedCount, miss.DroppedBy).Should().Be(
            (_two, _two.AddSeconds(2), 3L, (long)dropped, dropped == 0 ? null : (RecurringMissDropReason?)RecurringMissDropReason.MisfirePolicy),
            "only the three late instants are missed");
        miss.Occurrences.Select(o => o.ScheduledFor).Should().Equal(
            policy == MisfirePolicy.RunOnce ? [_two.AddSeconds(3)] : keptLate, "RunOnce's catch-up is the oldest on-time occurrence");
        scheduler.MissedOf(_job).Should().ContainSingle().Which.Miss.Should().Be(miss);

        var logged = policy switch
        {
            MisfirePolicy.RunOnce => "RecurringMissCaughtUp",
            MisfirePolicy.Skip => "RecurringMissDropped",
            _ when dropped == 0 => "RecurringMissRunAll",
            _ => "RecurringMissRunAllDropped",
        };
        _missLogs.Should().AllSatisfy(name => scheduler.Logged(name, _job).Should().HaveCount(name == logged ? 1 : 0, $"{policy}({max}) logs {logged}"));
        var log = scheduler.Logged(logged, _job)[0];
        (log.Value("MissedCount"), log.Value("FirstMissed"), log.Value("LastMissed")).Should().Be((3L, _two, _two.AddSeconds(2)));
        log.Value("LateBy").Should().Be(TimeSpan.FromSeconds(5.5), "the trigger ran at 02:00:07.5, 5.5 s after the last missed instant");
        switch (logged)
        {
            case "RecurringMissCaughtUp":
                (log.Value("OccurrenceId"), log.Value("ScheduledFor")).Should().Be((occurrences[0].Id, _two.AddSeconds(3)));
                break;
            case "RecurringMissDropped":
                log.Value("OnTimeCount").Should().Be(5);
                break;
            case "RecurringMissRunAll":
                (log.Value("CreatedCount"), log.Value("FirstCreated"), log.Value("LastCreated")).Should().Be((8, _two, _two.AddSeconds(7)));
                break;
            default:
                (log.Value("CreatedCount"), log.Value("FirstCreated"), log.Value("LastCreated")).Should().Be(
                    (keptLate.Length + 5, keptLate.Length > 0 ? keptLate[0] : _two.AddSeconds(3), _two.AddSeconds(7)));
                (log.Value("DroppedCount"), log.Value("FirstDropped"), log.Value("LastDropped")).Should().Be(
                    ((long)dropped, _two, late[dropped - 1]), "the dropped ones are the oldest late instants");
                break;
        }
    }

    [Theory]
    [Trait("Req", "REQ-234")]
    [Trait("Req", "INV-207")]
    [Trait("Req", "REQ-216")]
    [Trait("Req", "REQ-217")]
    [Trait("Req", "REQ-218")]
    [Trait("Req", "REQ-219")]
    [Trait("Req", "REQ-242")]
    [InlineData(MisfirePolicy.RunOnce, 1)]
    [InlineData(MisfirePolicy.Skip, 1)]
    [InlineData(MisfirePolicy.RunAll, 1)]
    [InlineData(MisfirePolicy.RunAll, 1000)]
    public async Task WithMoreOnTimeInstantsDueThanOneWriteTakes_AWriteCreates1000_AndTheTriggerRunsAgainAtOnceForTheRest(MisfirePolicy policy, int max)
    {
        // MisfireThreshold 20 min, reached 1500 s after 02:00 on a 1-second schedule: the 300 instants before 02:05 are
        // late, and the 1201 from 02:05 to 02:25 on time.
        var store = new InMemoryJobStore(new ManualClock(_two.AddSeconds(1500)));
        await store.AddDirectlyAsync(new RecurringJobRecord
        {
            Name = _job,
            Origin = RecurringJobOrigin.Runtime,
            State = RecurringJobState.Active,
            JobName = "PlainJob",
            Schedule = _everySecond,
            MisfirePolicy = policy,
            MaxRunAllOccurrences = max,
            NextRunAt = _two,
        });
        var logs = new CapturingLoggerProvider();
        using var factory = LoggerFactory.Create(b => b.AddProvider(logs).SetMinimumLevel(LogLevel.Trace));
        var trigger = new Release().Writers(store, factory, bellhop: new BellhopOptions { MisfireThreshold = TimeSpan.FromMinutes(20) }).Trigger;
        var ct = TestContext.Current.CancellationToken;
        LogEntry[] MissWarnings() => [.. logs.Entries.Where(e => _missLogs.Contains(e.EventId.Name))];

        (await trigger.TriggerDueAsync(store, ct)).RunAgain.Should().BeTrue("the write left on-time instants due");
        (await store.AllOccurrencesAsync(_job, ct)).Select(o => o.ScheduledFor).Should().Equal(Seconds(300, 1299), "one write creates at most 1000");
        (await store.RecurringAsync(_job))!.NextRunAt.Should().Be(_two.AddSeconds(1300), "the next run is the first instant the write left");
        var warned = MissWarnings().Should().ContainSingle("the first write covered the late instants").Subject;

        (await trigger.TriggerDueAsync(store, ct)).RunAgain.Should().BeFalse("the second write left nothing due");
        MissWarnings().Should().Equal([warned], "the second write covered on-time instants only");
        (await store.AllOccurrencesAsync(_job, ct)).Select(o => o.ScheduledFor).Should().Equal(Seconds(300, 1500), "each on-time instant has one occurrence");
        (await store.RecurringAsync(_job))!.NextRunAt.Should().Be(_two.AddSeconds(1501));

        var miss = (await store.GetRecurringMissesAsync(0, 10, ct)).Should().ContainSingle("the first write recorded the late instants").Subject;
        (miss.FirstMissed, miss.LastMissed, miss.MissedCount, miss.DroppedCount).Should().Be(
            (_two, _two.AddSeconds(299), 300L, policy == MisfirePolicy.RunOnce ? 0L : 300L));
        miss.Occurrences.Select(o => o.ScheduledFor).Should().Equal(policy == MisfirePolicy.RunOnce ? [_two.AddSeconds(300)] : []);
    }

    [Fact]
    [Trait("Req", "REQ-220")]
    [Trait("Req", "REQ-169")]
    [Trait("Req", "NFR-51")]
    public async Task AStoreAnswerThatBreaksTheContract_AfterTheWriteLanded_IsLogged_AndTheMissIsStillLoggedAndRaised()
    {
        await using var scheduler = await Schedulers.StartAsync(At(2026, 11, 10, 1, 30));
        await scheduler.AddAsync(_job, _hourly, _two, MisfirePolicy.RunOnce);
        scheduler.Node.Store.CorruptRecurringWrite = result =>
            result is { Miss.RecurringJobName: _job } ? new RecurringJobWriteResult(result.Written, [], result.Miss) : result;

        await scheduler.PollAtAsync(At(2026, 11, 10, 5, 10));

        scheduler.Node.Logged("RecurringTriggerFailed").Should().ContainSingle()
            .Which.Exception!.ToString().Should().Contain("Its write landed");
        scheduler.Logged("RecurringMissCaughtUp", _job).Should().ContainSingle();
        scheduler.MissedOf(_job).Should().ContainSingle();
        scheduler.Node.Store.CorruptRecurringWrite = null;
        await scheduler.PollAtAsync(At(2026, 11, 10, 5, 20));
        (await scheduler.OccurrencesAsync(_job)).Should().ContainSingle("the write landed once, and the next run had moved on");
    }

    [Fact]
    [Trait("Req", "REQ-216")]
    [Trait("Req", "NFR-51")]
    public async Task AJobWhoseWriteFails_HoldsBackNoOtherDueJob_AndThePassFailsNamingIt()
    {
        await using var scheduler = await Schedulers.StartAsync(_two.AddMinutes(-1));
        await scheduler.AddAsync("a-first", _hourly, _two);
        await scheduler.AddAsync("b-second", _hourly, _two.AddSeconds(1));
        scheduler.Node.Store.BeforeRecurringWrite = name => name == "a-first" ? throw new TimeoutException("the store did not answer") : Task.CompletedTask;

        await scheduler.PollAtAsync(_two.AddSeconds(5));

        (await scheduler.OccurrencesAsync("b-second")).Should().ContainSingle("the job behind the failing one is triggered");
        (await scheduler.OccurrencesAsync("a-first")).Should().BeEmpty();
        scheduler.Node.Logged("RecurringTriggerFailed").Should().NotBeEmpty().And.AllSatisfy(e => e.Exception!.ToString().Should().Contain("\"a-first\""));
    }

    /// <summary>The instants from 02:00 plus <paramref name="first"/> seconds to plus <paramref name="last"/>, one a second.</summary>
    private static DateTimeOffset[] Seconds(int first, int last) => [.. Enumerable.Range(first, last - first + 1).Select(s => _two.AddSeconds(s))];

    private sealed class ThrowingMissObserver : IJobEvents
    {
        public Task OnRecurringMissed(RecurringMissedEvent missed, CancellationToken ct) => throw new InvalidOperationException("OnRecurringMissed fails");
    }
}
