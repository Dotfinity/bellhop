using Bellhop.Jobs;
using Bellhop.Scheduling;
using Bellhop.Storage;
using static Bellhop.Tests.TestSupport.OccurrenceStore;

namespace Bellhop.Tests.Storage;

/// <summary>
/// The in-memory store skipping a recurring job's waiting occurrences in the same write that pauses, orphans or removes
/// it, and never in any other write; skipping the waiting occurrences of a name no longer stored instead of starting
/// them; and the races of those writes with a waiting start and with a trigger now.
/// </summary>
public sealed class StoppedOccurrenceStoreTests
{
    private const string _name = "sync-crm";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Each write that stops a recurring job, from the state it is made in, and the reason it skips with.</summary>
    public static TheoryData<string, RecurringJobState, RecurringOccurrenceSkipReason> StopWrites => new()
    {
        { "pause", RecurringJobState.Active, RecurringOccurrenceSkipReason.Paused },
        { "orphaning", RecurringJobState.Active, RecurringOccurrenceSkipReason.Orphaned },
        { "orphaning", RecurringJobState.Paused, RecurringOccurrenceSkipReason.Orphaned },
        { "removal", RecurringJobState.Active, RecurringOccurrenceSkipReason.Removed },
        { "removal", RecurringJobState.Paused, RecurringOccurrenceSkipReason.Removed },
        { "removal", RecurringJobState.Orphaned, RecurringOccurrenceSkipReason.Removed },
    };

    /// <summary>Writes that change a recurring job without stopping it, from the state each is made in.</summary>
    public static TheoryData<string, RecurringJobState> OtherWrites => new()
    {
        { "resume", RecurringJobState.Paused },
        { "restore", RecurringJobState.Orphaned },
        { "edit", RecurringJobState.Active },
        { "edit", RecurringJobState.Paused },
        { "edit", RecurringJobState.Orphaned },
    };

    [Fact]
    [Trait("Req", "REQ-237")]
    [Trait("Req", "REQ-214")]
    [Trait("Req", "REQ-215")]
    public async Task APause_SkipsBothWaitingOccurrencesOfAQueue2Job_AsPaused_AndNeitherStartsAfterTheResume()
    {
        var store = new OccurrenceStore();
        var first = await store.StartedAsync(_name, OverlapPolicy.Queue, JobState.Processing, max: 2);
        var second = await store.CreateAsync(_name, OverlapPolicy.Queue, max: 2);
        var third = await store.CreateAsync(_name, OverlapPolicy.Queue, max: 2);
        var running = store.Memory.Job(first);
        var history = store.Memory.History(first).Count;

        await WriteAsync(store, "pause");

        var occurrences = await store.OccurrencesAsync(_name);
        occurrences.Skip(1).Should().Equal(
            second.Occurrence with { State = RecurringOccurrenceState.Skipped, SkipReason = RecurringOccurrenceSkipReason.Paused },
            third.Occurrence with { State = RecurringOccurrenceState.Skipped, SkipReason = RecurringOccurrenceSkipReason.Paused });
        (occurrences[0].State, occurrences[0].JobId).Should().Be((RecurringOccurrenceState.Started, (JobId?)first), "only waiting occurrences are skipped");
        store.Memory.Job(first).Should().BeEquivalentTo(running, "the processing job is left as it is");
        store.Memory.History(first).Should().HaveCount(history);

        await WriteAsync(store, "resume");
        await store.MoveAsync(first, JobState.Succeeded);

        (await store.StartWaitingAsync()).Should().BeEmpty("a skipped occurrence never starts, not even after a resume");
        (await store.JobsAsync()).Should().ContainSingle().Which.Id.Should().Be(first);
    }

    [Theory]
    [Trait("Req", "REQ-237")]
    [Trait("Req", "REQ-205")]
    [Trait("Req", "REQ-207")]
    [Trait("Req", "REQ-213")]
    [Trait("Req", "REQ-214")]
    [Trait("Req", "REQ-231")]
    [MemberData(nameof(StopWrites))]
    public async Task AWriteThatStopsTheJob_SkipsEachWaitingOccurrence_WithItsReason_AndRecordsTheSkipAsTheLastOutcome(
        string write, RecurringJobState from, RecurringOccurrenceSkipReason reason)
    {
        var store = new OccurrenceStore();
        var first = await store.StartedAsync(_name, OverlapPolicy.Queue, JobState.Processing, max: 2);
        await SetStateAsync(store, from);
        var waiting = new[] { await store.CreateAsync(_name, OverlapPolicy.Queue, max: 2), await store.CreateAsync(_name, OverlapPolicy.Queue, max: 2) };
        var jobs = await store.JobsAsync();
        store.Clock.Now += TimeSpan.FromMinutes(3);

        await WriteAsync(store, write);

        (await store.OccurrencesAsync(_name)).Skip(1).Select(o => (o.Id, o.State, o.SkipReason, o.JobId)).Should().Equal(
            waiting.Select(w => (w.Occurrence.Id, RecurringOccurrenceState.Skipped, (RecurringOccurrenceSkipReason?)reason, (JobId?)null)));
        (await store.JobsAsync()).Should().BeEquivalentTo(jobs, "no job is created or changed");
        store.Memory.Job(first).State.Should().Be(JobState.Processing);
        (await store.Store.GetLastOutcomeAsync(_name, Ct)).Should().Be(new RecurringJobOutcome
        {
            Kind = RecurringJobOutcomeKind.Skipped,
            OccurrenceId = waiting[1].Occurrence.Id,
            ScheduledFor = waiting[1].Occurrence.ScheduledFor,
            SkipReason = reason,
            At = store.Clock.Now,
        });
    }

    [Theory]
    [Trait("Req", "REQ-237")]
    [MemberData(nameof(OtherWrites))]
    public async Task AWriteThatDoesNotStopTheJob_SkipsNothing_SoTheWaitingOccurrenceStillStartsInItsTurn(string write, RecurringJobState from)
    {
        var store = new OccurrenceStore();
        var first = await store.StartedAsync(_name, OverlapPolicy.Queue, JobState.Processing);
        await SetStateAsync(store, from);
        var waiting = await store.CreateAsync(_name, OverlapPolicy.Queue);

        await WriteAsync(store, write);

        (await store.OccurrencesAsync(_name))[1].Should().Be(waiting.Occurrence);
        (await store.Store.GetLastOutcomeAsync(_name, Ct)).Should().BeNull("nothing ended");
        await store.MoveAsync(first, JobState.Succeeded);
        (await store.StartWaitingAsync()).Should().ContainSingle().Which.Occurrence.State.Should().Be(RecurringOccurrenceState.Started);
    }

    [Theory]
    [Trait("Req", "REQ-237")]
    [Trait("Req", "TECH-45")]
    [InlineData("pause")]
    [InlineData("orphaning")]
    [InlineData("removal")]
    public async Task AStopWriteThatLosesItsCompareAndSet_SkipsNothing_AndChangesNothing(string write)
    {
        var store = new OccurrenceStore();
        await store.StartedAsync(_name, OverlapPolicy.Queue, JobState.Processing);
        var waiting = await store.CreateAsync(_name, OverlapPolicy.Queue);
        var stale = (await store.RecurringAsync(_name))!;
        var edited = await EditAsync(store, j => j with { Schedule = "30 * * * *" });

        var landed = await store.Store.ReplaceRecurringAsync(stale, Stop(stale, write), Ct);

        landed.Should().BeFalse("the job changed after it was read");
        (await store.RecurringAsync(_name)).Should().Be(edited);
        (await store.OccurrencesAsync(_name))[1].Should().Be(waiting.Occurrence, "the lost write skipped nothing");
        (await store.Store.GetLastOutcomeAsync(_name, Ct)).Should().BeNull();
    }

    [Fact]
    [Trait("Req", "REQ-237")]
    public async Task AStopWrite_LeavesTheOccurrencesOfOtherRecurringJobsAlone()
    {
        var store = new OccurrenceStore();
        await store.StartedAsync(_name, OverlapPolicy.Queue, JobState.Processing);
        await store.CreateAsync(_name, OverlapPolicy.Queue);
        await store.StartedAsync("other-sync", OverlapPolicy.Queue, JobState.Processing);
        var other = await store.CreateAsync("other-sync", OverlapPolicy.Queue);

        await WriteAsync(store, "pause");

        (await store.OccurrencesAsync("other-sync"))[1].Should().Be(other.Occurrence);
        (await store.OccurrencesAsync(_name))[1].State.Should().Be(RecurringOccurrenceState.Skipped);
    }

    [Theory]
    [Trait("Req", "REQ-237")]
    [Trait("Req", "REQ-226")]
    [InlineData(RecurringJobState.Paused)]
    [InlineData(RecurringJobState.Orphaned)]
    public async Task AnOccurrenceThatWaitsAfterThePauseOrOrphaning_IsNotSkipped_AndStartsInItsTurn(RecurringJobState state)
    {
        var store = new OccurrenceStore();
        var first = await store.StartedAsync(_name, OverlapPolicy.Queue, JobState.Processing);
        await SetStateAsync(store, state);

        var waiting = await store.CreateAsync(_name, OverlapPolicy.Queue);

        waiting.Occurrence.State.Should().Be(RecurringOccurrenceState.Waiting, "a trigger now is allowed while the job is paused or orphaned");
        await store.MoveAsync(first, JobState.Succeeded);
        (await store.StartWaitingAsync()).Should().ContainSingle().Which.Occurrence.State.Should().Be(
            RecurringOccurrenceState.Started, "the skip applies to the occurrences waiting at the write");
    }

    [Fact]
    [Trait("Req", "REQ-237")]
    [Trait("Req", "REQ-231")]
    public async Task AWaitingOccurrenceOfANameNoLongerStored_IsSkippedAsRemovedByTheNextWaitingStart_EvenWithItsEarlierJobUnfinished()
    {
        var store = new OccurrenceStore();
        var first = await store.StartedAsync(_name, OverlapPolicy.Queue, JobState.Processing, max: 2);
        await WriteAsync(store, "removal");

        // Two trigger nows whose writes landed after the removal, as when they read the job just before it.
        var late = new[]
        {
            await store.Store.CreateOccurrenceAsync(Occurrence(_name, OverlapPolicy.Queue, max: 2), Trigger, Ct),
            await store.Store.CreateOccurrenceAsync(Occurrence(_name, OverlapPolicy.Queue, max: 2), Trigger, Ct),
        };
        late.Select(d => d.Occurrence.State).Should().AllBeEquivalentTo(RecurringOccurrenceState.Waiting);
        store.Clock.Now += TimeSpan.FromMinutes(1);

        var decisions = await store.StartWaitingAsync();

        decisions.Select(d => (d.Occurrence.Id, d.Occurrence.State, d.Occurrence.SkipReason, d.Job)).Should().Equal(
            late.Select(d => (d.Occurrence.Id, RecurringOccurrenceState.Skipped, (RecurringOccurrenceSkipReason?)RecurringOccurrenceSkipReason.Removed, (JobInfo?)null)));
        (await store.JobsAsync()).Should().ContainSingle().Which.Id.Should().Be(first, "nothing starts for a removed job");
        (await store.Store.GetLastOutcomeAsync(_name, Ct))!.Should().Match<RecurringJobOutcome>(o =>
            o.Kind == RecurringJobOutcomeKind.Skipped && o.OccurrenceId == late[1].Occurrence.Id && o.At == store.Clock.Now);
        (await store.StartWaitingAsync()).Should().BeEmpty("nothing is left waiting");
    }

    [Fact]
    [Trait("Req", "REQ-237")]
    [Trait("Req", "REQ-231")]
    public async Task AddingTheNameAgain_SkipsAsRemovedWhatALateTriggerLeftWaiting_SoItNeverStartsForTheNewJob()
    {
        var store = new OccurrenceStore();
        var first = await store.StartedAsync(_name, OverlapPolicy.Queue, JobState.Processing);
        await WriteAsync(store, "removal");
        var late = await store.Store.CreateOccurrenceAsync(Occurrence(_name, OverlapPolicy.Queue), Trigger, Ct);
        store.Clock.Now += TimeSpan.FromMinutes(1);

        (await store.Store.AddRecurringJobAsync(store.Recurring(_name, OverlapPolicy.Queue), Ct)).Should().BeTrue();

        (await store.OccurrencesAsync(_name))[1].Should().Be(
            late.Occurrence with { State = RecurringOccurrenceState.Skipped, SkipReason = RecurringOccurrenceSkipReason.Removed });
        (await store.Store.GetLastOutcomeAsync(_name, Ct))!.Should().Match<RecurringJobOutcome>(
            o => o.OccurrenceId == late.Occurrence.Id && o.SkipReason == RecurringOccurrenceSkipReason.Removed && o.At == store.Clock.Now);
        await store.MoveAsync(first, JobState.Succeeded);
        (await store.StartWaitingAsync()).Should().BeEmpty("the new job's occurrences are its own");
    }

    [Fact]
    [Trait("Req", "REQ-237")]
    public async Task AnAddThatFindsTheNameTaken_SkipsNothing()
    {
        var store = new OccurrenceStore();
        await store.StartedAsync(_name, OverlapPolicy.Queue, JobState.Processing);
        var waiting = await store.CreateAsync(_name, OverlapPolicy.Queue);

        (await store.Store.AddRecurringJobAsync(store.Recurring(_name, OverlapPolicy.Queue), Ct)).Should().BeFalse();

        (await store.OccurrencesAsync(_name))[1].Should().Be(waiting.Occurrence);
    }

    [Fact]
    [Trait("Req", "REQ-237")]
    public async Task AWaitingStartThatSkipsAsRemoved_StopsAtItsMaximum_AndTheNextCallSkipsTheRest()
    {
        var store = new OccurrenceStore();
        await store.StartedAsync(_name, OverlapPolicy.Queue, JobState.Processing, max: 3);
        await WriteAsync(store, "removal");
        for (var i = 0; i < 3; i++)
        {
            await store.Store.CreateOccurrenceAsync(Occurrence(_name, OverlapPolicy.Queue, max: 3), Trigger, Ct);
        }

        (await store.StartWaitingAsync(maxCount: 2)).Should().HaveCount(2);
        (await store.StartWaitingAsync(maxCount: 2)).Should().ContainSingle();
        (await store.OccurrencesAsync(_name)).Skip(1).Should().OnlyContain(o => o.SkipReason == RecurringOccurrenceSkipReason.Removed);
    }

    [Fact]
    [Trait("Req", "REQ-237")]
    [Trait("Req", "REQ-224")]
    [Trait("Req", "REQ-214")]
    public async Task APauseRacingTheStartOfAWaitingOccurrence_EndsItStartedWithOneJob_OrSkippedAsPausedWithNone_NeverBoth()
    {
        var seen = new HashSet<RecurringOccurrenceState>();
        for (var round = 0; round < 200; round++)
        {
            var store = new OccurrenceStore();
            var first = await store.StartedAsync(_name, OverlapPolicy.Queue, JobState.Processing);
            var waiting = await store.CreateAsync(_name, OverlapPolicy.Queue);
            await store.MoveAsync(first, JobState.Succeeded);
            var read = (await store.RecurringAsync(_name))!;
            using var barrier = new Barrier(2);
            var jitter = new Random(round).Next(2000);

            var pause = Task.Run(() => { barrier.SignalAndWait(Ct); Thread.SpinWait(jitter); return store.Store.ReplaceRecurringAsync(read, Stop(read, "pause"), Ct); }, Ct);
            var start = Task.Run(() => { barrier.SignalAndWait(Ct); return store.StartWaitingAsync(); }, Ct);
            var (paused, started) = (await pause, await start);

            paused.Should().BeTrue($"round {round}: a waiting start does not change the recurring job");
            var occurrence = (await store.OccurrencesAsync(_name))[1];
            seen.Add(occurrence.State);
            var jobs = await store.JobsAsync();
            if (occurrence.State == RecurringOccurrenceState.Started)
            {
                started.Should().ContainSingle($"round {round}").Which.Occurrence.Id.Should().Be(waiting.Occurrence.Id);
                jobs.Should().HaveCount(2, $"round {round}: the start landed first and enqueued one job");
                occurrence.JobId.Should().Be(jobs[1].Id);
            }
            else
            {
                (occurrence.State, occurrence.SkipReason, occurrence.JobId).Should().Be(
                    (RecurringOccurrenceState.Skipped, (RecurringOccurrenceSkipReason?)RecurringOccurrenceSkipReason.Paused, (JobId?)null), $"round {round}");
                started.Should().BeEmpty($"round {round}: the pause landed first, so nothing was left to start");
                jobs.Should().ContainSingle($"round {round}");
            }
        }

        seen.Should().NotBeEmpty();
    }

    [Theory]
    [Trait("Req", "REQ-237")]
    [Trait("Req", "REQ-226")]
    [InlineData("removal", RecurringOccurrenceSkipReason.Removed)]
    [InlineData("orphaning", RecurringOccurrenceSkipReason.Orphaned)]
    public async Task ARemovalOrOrphaningRacingATriggerNow_NeverLeavesItsOccurrenceToStartForAJobThatIsGone(string write, RecurringOccurrenceSkipReason reason)
    {
        for (var round = 0; round < 200; round++)
        {
            var store = new OccurrenceStore();
            var first = await store.StartedAsync(_name, OverlapPolicy.Queue, JobState.Processing);
            var read = (await store.RecurringAsync(_name))!;
            using var barrier = new Barrier(2);
            var jitter = new Random(round).Next(2000);

            var stop = Task.Run(() => { barrier.SignalAndWait(Ct); Thread.SpinWait(jitter); return store.Store.ReplaceRecurringAsync(read, Stop(read, write), Ct); }, Ct);
            var trigger = Task.Run(() => { barrier.SignalAndWait(Ct); return store.Store.CreateOccurrenceAsync(Occurrence(_name, OverlapPolicy.Queue), Trigger, Ct); }, Ct);
            var (stopped, decided) = (await stop, await trigger);

            stopped.Should().BeTrue($"round {round}");
            decided.Occurrence.State.Should().Be(RecurringOccurrenceState.Waiting, $"round {round}: the earlier job is unfinished");
            var occurrence = (await store.OccurrencesAsync(_name))[1];
            if (occurrence.State == RecurringOccurrenceState.Skipped)
            {
                occurrence.SkipReason.Should().Be(reason, $"round {round}: the trigger landed first and the {write} skipped its occurrence");
                continue;
            }

            // The trigger landed after the write: an orphaned job may be triggered now, a removed one has nothing to start.
            await store.MoveAsync(first, JobState.Succeeded);
            var decisions = await store.StartWaitingAsync();
            decisions.Should().ContainSingle($"round {round}").Which.Occurrence.State.Should().Be(
                write == "removal" ? RecurringOccurrenceState.Skipped : RecurringOccurrenceState.Started, $"round {round}");
        }
    }

    /// <summary>Moves the stored job into <paramref name="state"/>, before any occurrence waits, so the move skips none.</summary>
    private static async Task SetStateAsync(OccurrenceStore store, RecurringJobState state)
    {
        (await store.OccurrencesAsync(_name)).Should().NotContain(o => o.State == RecurringOccurrenceState.Waiting, "the test sets the state first");
        switch (state)
        {
            case RecurringJobState.Paused:
                await EditAsync(store, j => j with { State = RecurringJobState.Paused });
                break;
            case RecurringJobState.Orphaned:
                await EditAsync(store, j => j with { State = RecurringJobState.Orphaned, StateBeforeOrphan = j.State });
                break;
        }
    }

    private static async Task<RecurringJobRecord?> EditAsync(OccurrenceStore store, Func<RecurringJobRecord, RecurringJobRecord?> edit)
    {
        var read = (await store.RecurringAsync(_name))!;
        (await store.Store.ReplaceRecurringAsync(read, edit(read), Ct)).Should().BeTrue("nothing else writes the job");
        return await store.RecurringAsync(_name);
    }

    private static Task<RecurringJobRecord?> WriteAsync(OccurrenceStore store, string write) => EditAsync(store, read => Stop(read, write));

    /// <summary>The record a write of the kind leaves, or null for a removal.</summary>
    private static RecurringJobRecord? Stop(RecurringJobRecord read, string write) => write switch
    {
        "pause" => read with { State = RecurringJobState.Paused },
        "orphaning" => read with { State = RecurringJobState.Orphaned, StateBeforeOrphan = read.State },
        "removal" => null,
        "resume" => read with { State = RecurringJobState.Active },
        "restore" => read with { State = read.StateBeforeOrphan!.Value, StateBeforeOrphan = null },
        "edit" => read with { Schedule = "15 * * * *" },
        _ => throw new ArgumentOutOfRangeException(nameof(write), write, "Not a write the tests make."),
    };
}
