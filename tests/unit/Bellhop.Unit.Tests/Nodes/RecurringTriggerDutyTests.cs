using Bellhop.Jobs;
using Bellhop.Nodes;
using Bellhop.Scheduling;
using Bellhop.Storage.Conformance.Checks;
using Bellhop.Storage;
using Bellhop.Tests.Scheduling;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using static Bellhop.Tests.Scheduling.ScheduleTesting;

namespace Bellhop.Tests.Nodes;

/// <summary>
/// How the recurring trigger duty paces its passes. It runs on a fake clock that it alone waits on and that the store
/// shares, and the test moves that clock to the end of each wait the duty starts, as time would pass, so each pass runs
/// at the time the duty chose.
/// </summary>
public sealed class RecurringTriggerDutyTests
{
    private const string _job = "every-second";

    private const string _everySecond = "* * * * * *";

    private static readonly DateTimeOffset _two = At(2026, 11, 10, 2);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "REQ-216")]
    [Trait("Req", "INV-207")]
    [Trait("Req", "REQ-222")]
    public async Task OnAScheduleFasterThanPollInterval_EachPassFindsOneInstant_SoUnderSkipEveryOccurrenceStarts()
    {
        await using var run = new PacedRun(TimeSpan.FromSeconds(5));
        await run.AddAsync(_job, _everySecond, _two, OverlapPolicy.Skip);
        run.Start();

        await run.RunUntilAsync(_two.AddSeconds(20.5));

        (await run.OccurrencesAsync(_job)).Select(o => (o.ScheduledFor, o.State)).Should().Equal(
            Seconds(0, 20).Select(at => (at, RecurringOccurrenceState.Started)),
            "a pass at each instant finds the earlier occurrence's job finished, so the overlap policy skips none");
        run.LandedWriteSizes(_job).Should().HaveCount(21).And.AllSatisfy(size => size.Should().Be(1, "each pass found one instant due"));
        run.WaitEnds.Should().Equal(
            Seconds(1, 21).Select(at => at.AddMilliseconds(1)), "the duty waits for the next instant and a millisecond's margin, not PollInterval");
    }

    [Fact]
    [Trait("Req", "REQ-216")]
    [Trait("Req", "INV-207")]
    [Trait("Req", "REQ-222")]
    public async Task APassThatTakesTime_DoesNotPushTheNextPassPastItsInstant_SoNoPassFindsTwo()
    {
        // Each pass takes 40 ms: a duty that waited a whole PollInterval after it would run 40 ms later each second, and
        // every 25th pass would find two instants due.
        await using var run = new PacedRun(TimeSpan.FromSeconds(1), passTime: TimeSpan.FromMilliseconds(40));
        await run.AddAsync(_job, _everySecond, _two, OverlapPolicy.Skip);
        run.Start();

        await run.RunUntilAsync(_two.AddSeconds(60.5));

        run.LandedWriteSizes(_job).Should().AllSatisfy(size => size.Should().Be(1, "no pass found two instants due"));
        var occurrences = await run.OccurrencesAsync(_job);
        occurrences.Should().AllSatisfy(o => o.State.Should().Be(RecurringOccurrenceState.Started, $"{o.ScheduledFor:O} had a pass of its own"));
        occurrences.Select(o => o.ScheduledFor).Should().Equal(Seconds(0, 60));
        run.WaitEnds.Should().Equal(
            Seconds(1, 61).Select(at => at.AddMilliseconds(1)), "each wait ends a millisecond after the next instant, however long the pass took");
    }

    [Fact]
    [Trait("Req", "REQ-216")]
    [Trait("Req", "INV-207")]
    public async Task WithTimersThatFireAMillisecondEarly_EveryPassThatWaitedForAnInstantFindsItDue()
    {
        await using var run = new PacedRun(TimeSpan.FromSeconds(5)) { TimersEarly = TimeSpan.FromMilliseconds(1) };
        await run.AddAsync(_job, _everySecond, _two, OverlapPolicy.Skip);
        run.Start();

        await run.RunUntilAsync(_two.AddSeconds(10.5));

        run.Store.DueReads.Should().Be(run.LandedWriteSizes(_job).Count, "no pass woke before its instant and found nothing due");
        (await run.OccurrencesAsync(_job)).Select(o => (o.ScheduledFor, o.State)).Should().Equal(
            Seconds(0, 10).Select(at => (at, RecurringOccurrenceState.Started)));
    }

    [Fact]
    [Trait("Req", "REQ-216")]
    public async Task WithTheNextInstantFarOff_TheDutyStillPollsEveryPollInterval()
    {
        await using var run = new PacedRun(TimeSpan.FromSeconds(5));
        await run.AddAsync(_job, "0 * * * *", _two, OverlapPolicy.Skip);
        run.Start();

        await run.RunUntilAsync(_two.AddSeconds(30));

        run.Started.Should().Equal(
            Enumerable.Range(0, 7).Select(i => (_two.AddSeconds(5 * i), TimeSpan.FromSeconds(5))),
            "the first pass knows the next run is an hour off, and the later ones find nothing due; another job can be added meanwhile");
        (await run.OccurrencesAsync(_job)).Should().ContainSingle().Which.ScheduledFor.Should().Be(_two);
    }

    [Fact]
    [Trait("Req", "REQ-216")]
    [Trait("Req", "NFR-51")]
    public async Task AFailedPass_WaitsPollInterval_NotForTheInstantThePassBeforeItNamed()
    {
        await using var run = new PacedRun(TimeSpan.FromSeconds(5));
        await run.AddAsync(_job, _everySecond, _two, OverlapPolicy.Skip);
        run.Store.BeforeRecurringWrite = _ =>
        {
            run.Store.DueReadFailure ??= new TimeoutException("the store did not answer");
            return Task.CompletedTask;
        };
        run.Start();

        await run.RunUntilAsync(_two.AddSeconds(2));

        run.Started.Should().Equal(
            [(_two, TimeSpan.FromMilliseconds(1001)), (_two.AddMilliseconds(1001), TimeSpan.FromSeconds(5))],
            "the pass at 02:00:01 failed reading the due jobs, so the duty retries at the next poll");
        run.Store.DueReads.Should().Be(2);
    }

    [Fact]
    [Trait("Req", "REQ-216")]
    [Trait("Req", "INV-207")]
    public async Task APassLongerThanTheGapToTheNextInstant_RunsTheNextPassAtOnce_AndEachInstantStillGetsOneOccurrence()
    {
        // The first pass takes 1.5 s after its write landed, so 02:00:01 has come when it ends.
        await using var run = new PacedRun(TimeSpan.FromSeconds(5));
        await run.AddAsync(_job, _everySecond, _two, OverlapPolicy.Allow);
        var slow = true;
        run.Store.CorruptRecurringWrite = result =>
        {
            if (slow)
            {
                slow = false;
                run.Clock.Advance(TimeSpan.FromSeconds(1.5));
            }

            return result;
        };
        run.Start();

        await run.RunUntilAsync(_two.AddSeconds(4.5));

        run.Started[0].Should().Be((_two.AddSeconds(1.5), TimeSpan.FromMilliseconds(501)), "the second pass ran with no wait, wrote 02:00:01, and waits for 02:00:02");
        run.Store.DueReads.Should().Be(run.Started.Count + 1, "one pass ran without a wait before it");
        run.LandedWriteSizes(_job).Should().AllSatisfy(size => size.Should().Be(1));
        (await run.OccurrencesAsync(_job)).Select(o => (o.ScheduledFor, o.State)).Should().Equal(
            Seconds(0, 4).Select(at => (at, RecurringOccurrenceState.Started)));
    }

    [Fact]
    [Trait("Req", "REQ-216")]
    [Trait("Req", "INV-207")]
    [Trait("Req", "REQ-222")]
    public async Task WithTheStoresClockTwoHoursBehindTheNodes_EachPassStillFindsOneInstant()
    {
        var behind = TimeSpan.FromHours(-2);
        await using var run = new PacedRun(TimeSpan.FromSeconds(5), storeOffset: behind);
        await run.AddAsync(_job, _everySecond, _two + behind, OverlapPolicy.Skip);
        run.Start();

        await run.RunUntilAsync(_two.AddSeconds(5.5));

        (await run.OccurrencesAsync(_job)).Select(o => (o.ScheduledFor, o.State)).Should().Equal(
            Seconds(0, 5).Select(at => (at + behind, RecurringOccurrenceState.Started)));
        run.LandedWriteSizes(_job).Should().AllSatisfy(size => size.Should().Be(1));
        run.WaitEnds.Should().Equal(
            Seconds(1, 6).Select(at => at.AddMilliseconds(1)), "the store's instants are mapped to the node's clock, two hours on");
    }

    [Fact]
    [Trait("Req", "REQ-216")]
    [Trait("Req", "INV-203")]
    public async Task AfterMaxPassesAtOnce_TheDutyWaitsPollInterval_ThoughAJobFallsDueSooner()
    {
        // Every write of "losing" loses, so each pass asks to run again at once. The store's clock reads a second
        // behind, so "soon" is read as due but not due yet, and each pass names it as due half a second later.
        await using var run = new PacedRun(TimeSpan.FromSeconds(5));
        await run.AddAsync("losing", "0 * * * *", _two.AddSeconds(-10), OverlapPolicy.Skip);
        await run.AddAsync("soon", "0 * * * *", _two.AddSeconds(-0.5), OverlapPolicy.Skip);
        run.Store.BeforeRecurringWrite = async name =>
        {
            if (name == "losing")
            {
                await run.Memory.EditDirectlyAsync(name, j => j with { MaxQueuedOccurrences = 3 - j.MaxQueuedOccurrences });
            }
        };
        run.Start(store => new ClockBehindStore(store, TimeSpan.FromSeconds(1)));

        await run.RunUntilAsync(_two);

        run.Started.Should().Equal(
            [(_two, TimeSpan.FromSeconds(5))], "after MaxPassesAtOnce passes in a row the duty waits PollInterval, not for the job due sooner");
        run.Store.DueReads.Should().Be(RecurringTriggerDuty.MaxPassesAtOnce);
        (await run.OccurrencesAsync("losing")).Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "REQ-216")]
    [Trait("Req", "INV-207")]
    [Trait("Req", "REQ-222")]
    public async Task AFastJob_KeepsAPassPerInstant_WhenAPassWritesOnlyASlowerJob()
    {
        // At 02:00:01 only "slow" is due, and its next run is a minute off; "fast" falls due at 02:00:02 all the same.
        await using var run = new PacedRun(TimeSpan.FromSeconds(5));
        await run.AddAsync("fast", "*/2 * * * * *", _two, OverlapPolicy.Skip);
        await run.AddAsync("slow", "0,1 * * * * *", _two, OverlapPolicy.Skip);
        run.Start();

        await run.RunUntilAsync(_two.AddSeconds(10.5));

        (await run.OccurrencesAsync("fast")).Select(o => (o.ScheduledFor, o.State)).Should().Equal(
            Enumerable.Range(0, 6).Select(i => (_two.AddSeconds(2 * i), RecurringOccurrenceState.Started)),
            "the duty woke for 02:00:02 though the pass at 02:00:01 wrote only the slow job");
        run.LandedWriteSizes("fast").Should().AllSatisfy(size => size.Should().Be(1, "no pass found two of its instants due"));
        (await run.OccurrencesAsync("slow")).Select(o => o.ScheduledFor).Should().Equal(_two, _two.AddSeconds(1));
    }

    /// <summary>The instants from 02:00 plus <paramref name="first"/> seconds to plus <paramref name="last"/>, one a second.</summary>
    private static DateTimeOffset[] Seconds(int first, int last) => [.. Enumerable.Range(first, last - first + 1).Select(s => _two.AddSeconds(s))];

    /// <summary>
    /// A recurring trigger duty over an in-memory store, both on one clock that only the duty waits on. The occurrences'
    /// jobs are finished before each wait ends, as a worker that keeps up would finish them.
    /// </summary>
    private sealed class PacedRun : IAsyncDisposable
    {
        private const string _node = "pacing-test";

        private readonly SemaphoreSlim _heldWrites = new(0);
        private readonly TimeSpan? _passTime;
        private readonly BellhopOptions _options;
        private RecurringTriggerDuty? _duty;
        private int _writesEntered;
        private int _writesReleased;
        private int _waitsSeen;

        /// <param name="pollInterval">The duty's PollInterval.</param>
        /// <param name="passTime">How long each trigger write takes: the clock moves on by it while the write is held.</param>
        /// <param name="storeOffset">How far the store's clock is from the node's.</param>
        public PacedRun(TimeSpan pollInterval, TimeSpan? passTime = null, TimeSpan storeOffset = default)
        {
            Clock = new WaitRecordingClock(_two);
            Memory = new InMemoryJobStore(new FollowingClock { Source = Clock, Offset = storeOffset });
            Store = new ObservedStore(Memory);
            _passTime = passTime;
            _options = new BellhopOptions { PollInterval = pollInterval };
        }

        public WaitRecordingClock Clock { get; }

        public InMemoryJobStore Memory { get; }

        /// <summary>The store as the duty sees it, unless <see cref="Start"/> was given another view of it.</summary>
        public ObservedStore Store { get; }

        /// <summary>Every wait the duty started, with the time it started, oldest first.</summary>
        public IReadOnlyList<(DateTimeOffset StartedAt, TimeSpan DueTime)> Started => [.. Clock.Started];

        /// <summary>When each wait the duty started ends, oldest first.</summary>
        public IReadOnlyList<DateTimeOffset> WaitEnds => [.. Clock.Started.Select(w => w.StartedAt + w.DueTime)];

        /// <summary>How much earlier than asked the duty's timers fire, as real timers that count whole milliseconds can; none by default.</summary>
        public TimeSpan TimersEarly { get; init; }

        public Task AddAsync(string name, string schedule, DateTimeOffset nextRunAt, OverlapPolicy overlap) =>
            Memory.AddDirectlyAsync(new RecurringJobRecord
            {
                Name = name,
                Origin = RecurringJobOrigin.Runtime,
                State = RecurringJobState.Active,
                JobName = "PlainJob",
                Schedule = schedule,
                OverlapPolicy = overlap,
                NextRunAt = nextRunAt,
            });

        /// <summary>Starts the duty, whose first pass runs at once, on the store or the view <paramref name="present"/> makes of it.</summary>
        public void Start(Func<ObservedStore, IJobStore>? present = null)
        {
            if (_passTime is not null)
            {
                Store.BeforeRecurringWrite = async _ =>
                {
                    Interlocked.Increment(ref _writesEntered);
                    await _heldWrites.WaitAsync(Ct);
                };
            }

            var trigger = new Release().Writers(Store, bellhop: _options, time: Clock).Trigger;
            TimeProvider dutyClock = TimersEarly > TimeSpan.Zero ? new EarlyTimerClock(Clock, TimersEarly) : Clock;
            _duty = new RecurringTriggerDuty(Options.Create(_options), trigger, dutyClock, NullLogger<RecurringTriggerDuty>.Instance);
            _duty.Start(present?.Invoke(Store) ?? Store);
        }

        /// <summary>
        /// Lets the duty run until it starts a wait that ends after <paramref name="end"/>: each time it waits, the
        /// occurrences' jobs are finished and the clock moves to the end of the wait.
        /// </summary>
        public async Task RunUntilAsync(DateTimeOffset end)
        {
            while (true)
            {
                var (startedAt, dueTime) = await NextWaitAsync();
                await FinishJobsAsync();
                if (startedAt + dueTime > end)
                {
                    return;
                }

                Clock.Advance(startedAt + dueTime - Clock.GetUtcNow());
            }
        }

        public Task<IReadOnlyList<RecurringOccurrence>> OccurrencesAsync(string name) => Memory.AllOccurrencesAsync(name, Ct);

        /// <summary>How many occurrences each landed trigger write of the job created, in order.</summary>
        public IReadOnlyList<int> LandedWriteSizes(string name) =>
            [.. Store.RecurringWrites.Where(w => w.Landed && w.Write.Read.Name == name).Select(w => w.Write.Occurrences.Count)];

        public async ValueTask DisposeAsync()
        {
            _heldWrites.Release(Volatile.Read(ref _writesEntered) - _writesReleased + 1);
            if (_duty is not null)
            {
                await _duty.StopAsync(Ct);
                _duty.Dispose();
            }

            _heldWrites.Dispose();
        }

        // The duty waits once after each run of passes, and only the test moves the clock, so the next wait recorded is
        // the one the duty is in. A write held meanwhile takes the pass time, and is then let through.
        private async Task<(DateTimeOffset StartedAt, TimeSpan DueTime)> NextWaitAsync()
        {
            await Eventually.Async(
                () => Clock.Started.Count > _waitsSeen,
                "the trigger duty started its next wait",
                () =>
                {
                    if (Volatile.Read(ref _writesEntered) > _writesReleased)
                    {
                        _writesReleased++;
                        Clock.Advance(_passTime!.Value);
                        _heldWrites.Release();
                    }
                });
            return Clock.Started.ElementAt(_waitsSeen++);
        }

        private async Task FinishJobsAsync()
        {
            foreach (var recurring in await Memory.GetRecurringJobsAsync(Ct))
            {
                foreach (var id in (await Memory.AllOccurrencesAsync(recurring.Name, Ct)).Select(o => o.JobId).OfType<JobId>())
                {
                    if (Memory.Job(id) is { State: JobState.Enqueued } job)
                    {
                        var claimed = await Memory.ClaimJobAsync(new JobClaim(_node, [job.Queue], [job.Name], TimeSpan.FromMinutes(5)), Ct);
                        claimed!.Job.Id.Should().Be(id, "the occurrence's job is the only one enqueued");
                        (await Memory.EndRunAsync(id, claimed.LeaseToken, _node, RunOutcome.Succeeded(), Ct)).Should().NotBeNull();
                    }
                }
            }
        }
    }

    /// <summary>
    /// The duty's view of the run's clock, whose one-shot timers fire <paramref name="early"/> before the time asked, as
    /// a timer that truncates to whole milliseconds can; one asked for no longer than that fires on time.
    /// </summary>
    private sealed class EarlyTimerClock(FakeTimeProvider inner, TimeSpan early) : TimeProvider
    {
        public override TimeZoneInfo LocalTimeZone => inner.LocalTimeZone;

        public override long TimestampFrequency => inner.TimestampFrequency;

        public override DateTimeOffset GetUtcNow() => inner.GetUtcNow();

        public override long GetTimestamp() => inner.GetTimestamp();

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
            inner.CreateTimer(callback, state, period == Timeout.InfiniteTimeSpan && dueTime > early ? dueTime - early : dueTime, period);
    }
}
