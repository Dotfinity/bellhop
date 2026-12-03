using Bellhop.Jobs;
using Bellhop.Nodes;
using Bellhop.Scheduling;
using Bellhop.Storage;
using Bellhop.Tests.Scheduling;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using static Bellhop.Tests.Scheduling.ScheduleTesting;

namespace Bellhop.Tests.Nodes;

/// <summary>
/// How the recurring trigger duty paces its passes. It runs on a fake clock that it alone waits on and that the store
/// shares, and the test moves that clock to the end of each wait the duty starts, as time would pass, so each pass runs
/// at the time the duty chose.
/// </summary>
public sealed class RecurringTriggerDutyTests
{
    private const string Job = "every-second";

    private const string EverySecond = "* * * * * *";

    private static readonly DateTimeOffset Two = At(2026, 11, 10, 2);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "REQ-216")]
    [Trait("Req", "INV-207")]
    [Trait("Req", "REQ-222")]
    public async Task OnAScheduleFasterThanPollInterval_EachPassFindsOneInstant_SoUnderSkipEveryOccurrenceStarts()
    {
        await using var run = new PacedRun(TimeSpan.FromSeconds(5));
        await run.AddAsync(Job, EverySecond, Two, OverlapPolicy.Skip);
        run.Start();

        await run.RunUntilAsync(Two.AddSeconds(20));

        (await run.OccurrencesAsync(Job)).Select(o => (o.ScheduledFor, o.State)).Should().Equal(
            Seconds(0, 20).Select(at => (at, RecurringOccurrenceState.Started)),
            "a pass at each instant finds the earlier occurrence's job finished, so the overlap policy skips none");
        run.LandedWriteSizes(Job).Should().HaveCount(21).And.AllSatisfy(size => size.Should().Be(1, "each pass found one instant due"));
        run.Waits.Should().AllSatisfy(wait => wait.Should().Be(TimeSpan.FromSeconds(1), "the duty waits for the next instant, not PollInterval"));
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
        await run.AddAsync(Job, EverySecond, Two, OverlapPolicy.Skip);
        run.Start();

        await run.RunUntilAsync(Two.AddSeconds(60));

        run.LandedWriteSizes(Job).Should().AllSatisfy(size => size.Should().Be(1, "no pass found two instants due"));
        var occurrences = await run.OccurrencesAsync(Job);
        occurrences.Should().AllSatisfy(o => o.State.Should().Be(RecurringOccurrenceState.Started, $"{o.ScheduledFor:O} had a pass of its own"));
        occurrences.Select(o => o.ScheduledFor).Should().Equal(Seconds(0, 60));
        run.Waits.Should().AllSatisfy(wait => wait.Should().Be(TimeSpan.FromMilliseconds(960), "the wait ends at the next instant"));
    }

    [Fact]
    [Trait("Req", "REQ-216")]
    public async Task WithTheNextInstantFarOff_TheDutyStillPollsEveryPollInterval()
    {
        await using var run = new PacedRun(TimeSpan.FromSeconds(5));
        await run.AddAsync(Job, "0 * * * *", Two, OverlapPolicy.Skip);
        run.Start();

        await run.RunUntilAsync(Two.AddSeconds(30));

        run.Started.Should().Equal(
            Enumerable.Range(0, 7).Select(i => (Two.AddSeconds(5 * i), TimeSpan.FromSeconds(5))),
            "the first pass knows the next run is an hour off, and the later ones find nothing due; another job can be added meanwhile");
        (await run.OccurrencesAsync(Job)).Should().ContainSingle().Which.ScheduledFor.Should().Be(Two);
    }

    [Fact]
    [Trait("Req", "REQ-216")]
    [Trait("Req", "INV-203")]
    public async Task AfterMaxPassesAtOnce_TheDutyWaitsPollInterval_ThoughAJobFallsDueSooner()
    {
        // Every write of "losing" loses, so each pass asks to run again at once. The store's clock reads a second
        // behind, so "soon" is read as due but not due yet, and each pass names it as due half a second later.
        await using var run = new PacedRun(TimeSpan.FromSeconds(5));
        await run.AddAsync("losing", "0 * * * *", Two.AddSeconds(-10), OverlapPolicy.Skip);
        await run.AddAsync("soon", "0 * * * *", Two.AddSeconds(-0.5), OverlapPolicy.Skip);
        run.Store.BeforeRecurringWrite = async name =>
        {
            if (name == "losing")
            {
                await run.Memory.EditDirectlyAsync(name, j => j with { MaxQueuedOccurrences = 3 - j.MaxQueuedOccurrences });
            }
        };
        run.Start(store => new ClockBehindStore(store, TimeSpan.FromSeconds(1)));

        await run.RunUntilAsync(Two);

        run.Started.Should().Equal(
            [(Two, TimeSpan.FromSeconds(5))], "after MaxPassesAtOnce passes in a row the duty waits PollInterval, not for the job due sooner");
        run.Store.DueReads.Should().Be(RecurringTriggerDuty.MaxPassesAtOnce);
        (await run.OccurrencesAsync("losing")).Should().BeEmpty();
    }

    /// <summary>The instants from 02:00 plus <paramref name="first"/> seconds to plus <paramref name="last"/>, one a second.</summary>
    private static DateTimeOffset[] Seconds(int first, int last) => [.. Enumerable.Range(first, last - first + 1).Select(s => Two.AddSeconds(s))];

    /// <summary>
    /// A recurring trigger duty over an in-memory store, both on one clock that only the duty waits on. The occurrences'
    /// jobs are finished before each wait ends, as a worker that keeps up would finish them.
    /// </summary>
    private sealed class PacedRun : IAsyncDisposable
    {
        private const string Node = "pacing-test";

        private readonly SemaphoreSlim _heldWrites = new(0);
        private readonly TimeSpan? _passTime;
        private readonly BellhopOptions _options;
        private RecurringTriggerDuty? _duty;
        private int _writesEntered;
        private int _writesReleased;
        private int _waitsSeen;

        /// <param name="pollInterval">The duty's PollInterval.</param>
        /// <param name="passTime">How long each trigger write takes: the clock moves on by it while the write is held.</param>
        public PacedRun(TimeSpan pollInterval, TimeSpan? passTime = null)
        {
            Clock = new WaitRecordingClock(Two);
            Memory = new InMemoryJobStore(Clock);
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

        public IReadOnlyList<TimeSpan> Waits => [.. Clock.Waits];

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
            _duty = new RecurringTriggerDuty(Options.Create(_options), trigger, Clock, NullLogger<RecurringTriggerDuty>.Instance);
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

        public Task<IReadOnlyList<RecurringOccurrence>> OccurrencesAsync(string name) => Memory.GetOccurrencesAsync(name, Ct);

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
                foreach (var id in (await Memory.GetOccurrencesAsync(recurring.Name, Ct)).Select(o => o.JobId).OfType<JobId>())
                {
                    if (Memory.Job(id) is { State: JobState.Enqueued } job)
                    {
                        var claimed = await Memory.ClaimJobAsync(new JobClaim(Node, [job.Queue], [job.Name], TimeSpan.FromMinutes(5)), Ct);
                        claimed!.Job.Id.Should().Be(id, "the occurrence's job is the only one enqueued");
                        (await Memory.MarkJobSucceededAsync(id, claimed.LeaseToken, Node, null, Ct)).Should().NotBeNull();
                    }
                }
            }
        }
    }
}
