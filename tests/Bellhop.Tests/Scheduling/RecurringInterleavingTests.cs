using System.Globalization;
using Bellhop.Scheduling;
using Bellhop.Storage;
using static Bellhop.Tests.Scheduling.ScheduleTesting;

namespace Bellhop.Tests.Scheduling;

/// <summary>
/// Every recurring write is a compare-and-set on what its writer read: each write's read and write are held apart while
/// another write lands between them, for every pair of writes and both orders, and the end state must be what the two
/// writes make one at a time, the interleaved one first, because the writer that lost read the job again and decided
/// anew. Then the regression cases the specification names, step by step.
/// </summary>
public sealed class RecurringInterleavingTests
{
    private const string Job = "nightly-export";

    private static readonly DateTimeOffset Two = At(2026, 11, 10, 2);

    private static readonly RecurringJobOptions Editable = new() { AllowRuntimeOverride = true };

    // A release whose code declares the job daily at 02:00, one that declares it daily at 04:00, and one that does not.
    private static readonly Release Declaring = new((Job, Cron.Daily(2), new PlainJob("ops", 1), Editable));
    private static readonly Release Changed = new((Job, Cron.Daily(4), new PlainJob("ops", 1), Editable));
    private static readonly Release Without = new();

    // The job's state before the pair of writes, and the store's time then.
    private static readonly Dictionary<string, (RecurringJobState State, DateTimeOffset Now)> Starts = new()
    {
        ["active, 02:00 overdue"] = (RecurringJobState.Active, Two.AddSeconds(2)),
        ["active, 02:00 not due yet"] = (RecurringJobState.Active, Two.AddSeconds(-1)),
        ["paused"] = (RecurringJobState.Paused, Two.AddSeconds(2)),
        ["orphaned"] = (RecurringJobState.Orphaned, Two.AddSeconds(2)),
    };

    // Every write INV-212 names, with the states it applies to, made by one node's writers.
    private static readonly Dictionary<string, (RecurringJobState[] From, Func<World, bool, Task> Run)> Writes = new()
    {
        ["trigger"] = ([RecurringJobState.Active], (w, hooked) => w.Of(Declaring, hooked).TriggerAsync(Ct)),
        ["schedule change"] = ([RecurringJobState.Active, RecurringJobState.Paused],
            (w, hooked) => w.Of(Declaring, hooked).Manager.AddOrUpdateAsync(Job, "0 5 * * *", new PlainJob("ops", 1), Editable, Ct)),
        ["definition update"] = ([RecurringJobState.Active, RecurringJobState.Paused], (w, hooked) => w.Of(Changed, hooked).ReconcileAsync(Ct)),
        ["pause"] = ([RecurringJobState.Active], (w, hooked) => w.Of(Declaring, hooked).Manager.PauseAsync(Job, Ct)),
        ["resume"] = ([RecurringJobState.Paused], (w, hooked) => w.Of(Declaring, hooked).Manager.ResumeAsync(Job, Ct)),
        ["orphaning"] = ([RecurringJobState.Active, RecurringJobState.Paused], (w, hooked) => w.Of(Without, hooked).ReconcileAsync(Ct)),
        ["restore"] = ([RecurringJobState.Orphaned], (w, hooked) => w.Of(Declaring, hooked).ReconcileAsync(Ct)),
        ["removal"] = ([RecurringJobState.Orphaned], (w, hooked) => w.Of(Declaring, hooked).Manager.RemoveAsync(Job, Ct)),
    };

    // What can land between a read and its write besides another write: maintenance turned on, and time passing.
    private static readonly Dictionary<string, (RecurringJobState[] From, Func<World, bool, Task> Run)> Others = new()
    {
        ["maintenance on"] = ([RecurringJobState.Active], (w, _) => w.Memory.SetMaintenanceAsync(true, Ct)),
        ["time passes"] = ([RecurringJobState.Active], (w, _) =>
        {
            w.Clock.Now += TimeSpan.FromSeconds(4);
            return Task.CompletedTask;
        }),

        // Past MisfireThreshold, so an instant a trigger read as on time is late at its write.
        ["a minute passes"] = ([RecurringJobState.Active], (w, _) =>
        {
            w.Clock.Now += TimeSpan.FromMinutes(1);
            return Task.CompletedTask;
        }),
    };

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static TheoryData<string, string, string> Pairs()
    {
        var data = new TheoryData<string, string, string>();
        foreach (var (start, (state, _)) in Starts)
        {
            foreach (var writer in Writes.Where(w => w.Value.From.Contains(state)).Select(w => w.Key))
            {
                foreach (var between in Writes.Concat(Others).Where(b => b.Value.From.Contains(state)).Select(b => b.Key))
                {
                    data.Add(start, writer, between);
                }
            }
        }

        return data;
    }

    [Theory]
    [Trait("Req", "INV-212")]
    [Trait("Req", "TECH-45")]
    [Trait("Req", "INV-201")]
    [Trait("Req", "INV-203")]
    [Trait("Req", "INV-210")]
    [Trait("Req", "REQ-242")]
    [Trait("Req", "REQ-216")]
    [Trait("Req", "REQ-204")]
    [Trait("Req", "REQ-205")]
    [Trait("Req", "REQ-206")]
    [Trait("Req", "REQ-207")]
    [Trait("Req", "REQ-212")]
    [Trait("Req", "REQ-213")]
    [Trait("Req", "REQ-214")]
    [Trait("Req", "REQ-215")]
    [Trait("Req", "REQ-241")]
    [MemberData(nameof(Pairs))]
    public async Task AWriteWithAnotherLandingBetweenItsReadAndItsWrite_EndsAsTheTwoWritesDoOneAtATime(string start, string writer, string between)
    {
        var interleaved = await World.StartAsync(start);
        var fired = false;
        interleaved.Hooked.BeforeRecurringWrite = async name =>
        {
            if (name == Job && !fired)
            {
                fired = true;
                await Run(between, interleaved, hooked: false);
            }
        };

        var error = await CaptureAsync(() => Run(writer, interleaved, hooked: true));
        if (!fired)
        {
            // The writer wrote nothing, so the other write comes after it.
            await Run(between, interleaved, hooked: false);
        }

        var sequential = await World.StartAsync(start);
        var first = fired ? between : writer;
        var then = fired ? writer : between;
        var sequentialError = await CaptureAsync(() => Run(first, sequential, hooked: false));
        var thenError = await CaptureAsync(() => Run(then, sequential, hooked: false));

        var what = $"from {start}, {writer} with {between} landing between its read and its write";
        (fired ? sequentialError : thenError).Should().BeNull($"{what}: the other write applies where it was made");
        error.Should().Be(fired ? thenError : sequentialError, $"{what}: the writer, reading again, answers as it does after the other write");
        (await interleaved.SnapshotAsync()).Should().BeEquivalentTo(await sequential.SnapshotAsync(), o => o.WithStrictOrdering(), what);
        await interleaved.CheckAsync(what);
    }

    [Fact]
    [Trait("Req", "SCN-216")]
    [Trait("Req", "INV-212")]
    [Trait("Req", "INV-207")]
    [Trait("Req", "REQ-242")]
    public async Task APauseThatLosesToATrigger_RecordsNoMiss_AndPausesTheJobOnceItReadsItAgain()
    {
        var world = await World.StartAsync("active, 02:00 overdue");
        world.Hooked.BeforeRecurringWrite = async name =>
        {
            world.Hooked.BeforeRecurringWrite = null;
            await world.Of(Declaring, hooked: false).TriggerAsync(Ct);
        };

        (await world.Of(Declaring, hooked: true).Manager.PauseAsync(Job, Ct)).Should().BeTrue();

        var job = (await world.Memory.RecurringAsync(Job))!;
        (job.State, job.NextRunAt).Should().Be((RecurringJobState.Paused, Two.AddDays(1)));
        (await world.Memory.GetOccurrencesAsync(Job, Ct)).Should().ContainSingle()
            .Which.Should().Match<RecurringOccurrence>(o => o.ScheduledFor == Two && o.State == RecurringOccurrenceState.Started);
        (await world.Memory.GetRecurringMissesAsync(0, 10, Ct)).Should().BeEmpty("the 02:00 instant was run on time, 2 s late");
    }

    [Fact]
    [Trait("Req", "SCN-217")]
    [Trait("Req", "INV-212")]
    [Trait("Req", "INV-201")]
    [Trait("Req", "REQ-242")]
    public async Task ATriggerThatLosesToAPause_CreatesNoOccurrence_AndThePauseRecordsTheInstantAsDropped()
    {
        var world = await World.StartAsync("active, 02:00 overdue");
        world.Hooked.BeforeRecurringWrite = async name =>
        {
            world.Hooked.BeforeRecurringWrite = null;
            await world.Of(Declaring, hooked: false).Manager.PauseAsync(Job, Ct);
        };

        await world.Of(Declaring, hooked: true).TriggerAsync(Ct);

        (await world.Memory.RecurringAsync(Job))!.State.Should().Be(RecurringJobState.Paused);
        (await world.Memory.GetOccurrencesAsync(Job, Ct)).Should().BeEmpty();
        var miss = (await world.Memory.GetRecurringMissesAsync(0, 10, Ct)).Should().ContainSingle().Subject;
        (miss.FirstMissed, miss.DroppedBy).Should().Be((Two, (RecurringMissDropReason?)RecurringMissDropReason.Paused));
        world.Hooked.RecurringWrites.Should().ContainSingle().Which.Landed.Should().BeFalse("the trigger's only write lost, and its reread found nothing to trigger");
    }

    [Fact]
    [Trait("Req", "INV-212")]
    [Trait("Req", "REQ-242")]
    [Trait("Req", "REQ-227")]
    public async Task AScheduleChangeThatReadAnOverdueInstant_WithATriggerLandingBetween_LeavesItRecordedOnce_AsRunByTheTrigger()
    {
        var world = await World.StartAsync("active, 02:00 overdue");
        world.Clock.Now = Two.AddMinutes(5);
        world.Hooked.BeforeRecurringWrite = async name =>
        {
            world.Hooked.BeforeRecurringWrite = null;
            await world.Of(Declaring, hooked: false).TriggerAsync(Ct);
        };

        await world.Of(Declaring, hooked: true).Manager.AddOrUpdateAsync(Job, "0 5 * * *", new PlainJob("ops", 1), Editable, Ct);

        var miss = (await world.Memory.GetRecurringMissesAsync(0, 10, Ct)).Should().ContainSingle("02:00 is recorded once, by the trigger that ran it 5 minutes late").Subject;
        (miss.DroppedBy, miss.Occurrences.Count).Should().Be(((RecurringMissDropReason?)null, 1));
        (await world.Memory.RecurringAsync(Job))!.Schedule.Should().Be("0 5 * * *");
    }

    [Theory]
    [Trait("Req", "INV-212")]
    [Trait("Req", "REQ-242")]
    [InlineData("orphaning")]
    [InlineData("schedule change")]
    public async Task AWriteThatReadAnActiveJob_LandingAfterAPause_DoesNotRepeatThePausesRecord(string write)
    {
        var world = await World.StartAsync("active, 02:00 overdue");
        world.Hooked.BeforeRecurringWrite = async name =>
        {
            world.Hooked.BeforeRecurringWrite = null;
            await world.Of(Declaring, hooked: false).Manager.PauseAsync(Job, Ct);
        };

        await Run(write, world, hooked: true);

        (await world.Memory.GetRecurringMissesAsync(0, 10, Ct)).Should().ContainSingle()
            .Which.DroppedBy.Should().Be(RecurringMissDropReason.Paused, "read again, the job is paused, so the write misses nothing");
    }

    [Fact]
    [Trait("Req", "INV-212")]
    [Trait("Req", "REQ-241")]
    [Trait("Req", "REQ-212")]
    public async Task AnUpdateToARunningReleasesCodeThatReadAnUnchangedSchedule_LosesToAnOperatorsScheduleEdit_AndThenRunsFromTheScheduleStored()
    {
        // A running release with the same schedule as the stored one, but another payload: its update keeps nextRunAt.
        var samePayloadChanged = new Release((Job, Cron.Daily(2), new PlainJob("ops", 2), Editable));
        var world = await World.StartAsync("active, 02:00 not due yet");
        world.Clock.Now = At(2026, 11, 10, 1);
        world.Hooked.BeforeRecurringWrite = async name =>
        {
            world.Hooked.BeforeRecurringWrite = null;
            await world.Of(Declaring, hooked: false).Manager.AddOrUpdateAsync(Job, "0 5 * * *", new PlainJob("ops", 1), Editable, Ct);
        };

        await world.Of(samePayloadChanged, hooked: true).ReconcileAsync(Ct);

        var job = (await world.Memory.RecurringAsync(Job))!;
        (job.Schedule, job.NextRunAt, job.DefinitionHash).Should().Be(
            ("0 2 * * *", Two, samePayloadChanged.HashOf(Job)),
            "the update lost, and read again it changed the edited schedule back, so nextRunAt is that of the schedule then stored");
        world.Hooked.RecurringWrites.Select(w => (w.Write.Read.Schedule, w.Landed)).Should().Equal(("0 2 * * *", false), ("0 5 * * *", true));
    }

    [Theory]
    [Trait("Req", "INV-212")]
    [Trait("Req", "REQ-206")]
    [Trait("Req", "REQ-213")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ARemovalAndARestoreOfOneOrphan_LandOneAfterTheOther_InEitherOrder(bool removalFirst)
    {
        var world = await World.StartAsync("orphaned");
        var (writer, between) = removalFirst ? ("restore", "removal") : ("removal", "restore");
        world.Hooked.BeforeRecurringWrite = async name =>
        {
            world.Hooked.BeforeRecurringWrite = null;
            await Run(between, world, hooked: false);
        };

        var error = await CaptureAsync(() => Run(writer, world, hooked: true));

        var job = await world.Memory.RecurringAsync(Job);
        if (removalFirst)
        {
            (error, job!.State, job.Origin).Should().Be(((string?)null, RecurringJobState.Active, RecurringJobOrigin.Code), "the restore read again, found no job and created it from its code");
        }
        else
        {
            (error, job!.State).Should().Be(("rejected WouldBeRecreated", RecurringJobState.Active), "the removal read again and found a code-defined job that is not orphaned");
        }
    }

    private static Task Run(string write, World world, bool hooked) =>
        (Writes.TryGetValue(write, out var w) ? w.Run : Others[write].Run)(world, hooked);

    private static async Task<string?> CaptureAsync(Func<Task> write)
    {
        try
        {
            await write();
            return null;
        }
        catch (RecurringJobRejectedException rejection)
        {
            return $"rejected {rejection.Reason}";
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException)
        {
            return exception.GetType().Name;
        }
    }

    /// <summary>One store holding the job in a start state, with a hooked view of it for the writer whose read and write are held apart.</summary>
    private sealed class World
    {
        private readonly Dictionary<(Release, bool), RecurringWriters> _writers = [];

        private World(ManualClock clock, InMemoryJobStore memory)
        {
            Clock = clock;
            Memory = memory;
            Hooked = new ObservedStore(memory);
        }

        public ManualClock Clock { get; }

        public InMemoryJobStore Memory { get; }

        public ObservedStore Hooked { get; }

        public static async Task<World> StartAsync(string start)
        {
            var (state, now) = Starts[start];
            var clock = new ManualClock(At(2026, 11, 10, 1));
            var memory = new InMemoryJobStore(clock);
            await ((IJobStore)memory).AddDirectlyAsync(Declaring[Job].Create(clock.Now) with
            {
                State = state,
                StateBeforeOrphan = state == RecurringJobState.Orphaned ? RecurringJobState.Active : null,
            });
            clock.Now = now;
            return new World(clock, memory);
        }

        /// <summary>The writers of a node on <paramref name="release"/>, on the hooked store or on the store itself.</summary>
        public RecurringWriters Of(Release release, bool hooked)
        {
            if (!_writers.TryGetValue((release, hooked), out var writers))
            {
                writers = release.Writers(hooked ? Hooked : Memory);
                _writers.Add((release, hooked), writers);
            }

            return writers;
        }

        /// <summary>The job, its occurrences, its records and the maintenance pause, without the store's counters.</summary>
        public async Task<object> SnapshotAsync()
        {
            IJobStore store = Memory;
            var job = await store.RecurringAsync(Job);
            var occurrences = (await store.GetOccurrencesAsync(Job, Ct)).Select(o => $"{o.ScheduledFor:O} {o.State} {o.SkipReason}");
            var misses = (await store.GetRecurringMissesAsync(0, 100, Ct)).Select(m =>
                string.Create(CultureInfo.InvariantCulture, $"{m.FirstMissed:O}..{m.LastMissed:O} x{m.MissedCount}, {m.DroppedCount} dropped by {m.DroppedBy}, {string.Join(",", m.Occurrences.Select(o => o.State))}"));
            var maintenance = (await store.GetProcessingControlsAsync(Ct)).MaintenanceOn;
            return new { Job = job is null ? null : job with { Version = 0 }, Occurrences = occurrences.ToList(), Misses = misses.ToList(), maintenance };
        }

        /// <summary>No instant of the job has two occurrences, and none is in two records or in a record and an occurrence of a trigger that dropped it.</summary>
        public async Task CheckAsync(string what)
        {
            IJobStore store = Memory;
            (await store.GetOccurrencesAsync(Job, Ct)).Select(o => o.ScheduledFor).Should().OnlyHaveUniqueItems(what);
            var recorded = (await store.GetRecurringMissesAsync(0, 100, Ct))
                .SelectMany(m => Enumerable.Range(0, (int)m.MissedCount).Select(i => m.FirstMissed.AddDays(i)));
            recorded.Should().OnlyHaveUniqueItems($"{what}: no instant of the daily job is recorded twice");
        }
    }
}
