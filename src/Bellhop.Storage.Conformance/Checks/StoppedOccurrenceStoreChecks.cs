using Bellhop.Jobs;
using Bellhop.Scheduling;
using Bellhop.Storage;
using static Bellhop.Storage.Conformance.Checks.RecurringStore;

namespace Bellhop.Storage.Conformance.Checks;

/// <summary>
/// The waiting occurrences of a recurring job that is paused, orphaned or removed, checked the same way on every store:
/// skipped in the same write that stops the job and in no other, skipped instead of started when the name is no longer
/// stored, and never both started and skipped when those writes race a waiting start or a trigger now.
/// </summary>
internal static class StoppedOccurrenceStoreChecks
{
    private const string _name = "sync-crm";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static async Task APause_SkipsBothWaitingOccurrencesOfAQueue2Job_AndNeitherStartsAfterTheResumeAsync(RecurringStore store)
    {
        var first = await store.StartedAsync(_name, OverlapPolicy.Queue, JobState.Processing, max: 2);
        var second = await store.CreateAsync(_name, OverlapPolicy.Queue, max: 2);
        var third = await store.CreateAsync(_name, OverlapPolicy.Queue, max: 2);
        var running = await store.JobAsync(first);
        var history = (await store.HistoryAsync(first)).Count;

        await WriteAsync(store, "pause");

        var occurrences = await store.OccurrencesAsync(_name);
        occurrences.Skip(1).Should().Equal(
            second.Occurrence with { State = RecurringOccurrenceState.Skipped, SkipReason = RecurringOccurrenceSkipReason.Paused },
            third.Occurrence with { State = RecurringOccurrenceState.Skipped, SkipReason = RecurringOccurrenceSkipReason.Paused });
        (occurrences[0].State, occurrences[0].JobId).Should().Be((RecurringOccurrenceState.Started, (JobId?)first), "only waiting occurrences are skipped");
        (await store.JobAsync(first)).Should().BeEquivalentTo(running, "the processing job is left as it is");
        (await store.HistoryAsync(first)).Should().HaveCount(history);

        await WriteAsync(store, "resume");
        await store.MoveAsync(first, JobState.Succeeded);

        (await store.StartWaitingAsync()).Should().BeEmpty("a skipped occurrence never starts, not even after a resume");
        (await store.JobsAsync()).Should().ContainSingle().Which.Id.Should().Be(first);
    }

    public static async Task AWriteThatStopsTheJob_SkipsEachWaitingOccurrence_WithItsReason_AndRecordsTheSkipAsTheLastOutcomeAsync(
        RecurringStore store, string write, RecurringJobState from, RecurringOccurrenceSkipReason reason)
    {
        await store.StartedAsync(_name, OverlapPolicy.Queue, JobState.Processing, max: 2);
        await SetStateAsync(store, from);
        await store.CreateAsync(_name, OverlapPolicy.Queue, max: 2);
        await store.CreateAsync(_name, OverlapPolicy.Queue, max: 2);
        await store.PassTimeAsync(TimeSpan.FromMinutes(3));
        var before = await store.OccurrencesAsync(_name);
        before.Skip(1).Select(o => o.State).Should().Equal([RecurringOccurrenceState.Waiting, RecurringOccurrenceState.Waiting], "the first job processes");
        var jobs = await store.JobsAsync();

        var (_, window) = await store.TimedAsync(() => WriteAsync(store, write));

        (await store.OccurrencesAsync(_name)).Should().Equal(
            before[0],
            before[1] with { State = RecurringOccurrenceState.Skipped, SkipReason = reason },
            before[2] with { State = RecurringOccurrenceState.Skipped, SkipReason = reason });
        (await store.JobsAsync()).Should().BeEquivalentTo(jobs, "no job is created or changed");
        ShouldBeSkipOf(await store.LastOutcomeAsync(_name), before[2], reason, window);
        (await store.StartWaitingAsync()).Should().BeEmpty("a skipped occurrence never starts");
    }

    public static async Task AWriteThatDoesNotStopTheJob_SkipsNothing_SoTheWaitingOccurrenceStillStartsInItsTurnAsync(
        RecurringStore store, string write, RecurringJobState from)
    {
        var first = await store.StartedAsync(_name, OverlapPolicy.Queue, JobState.Processing);
        await SetStateAsync(store, from);
        var waiting = await store.CreateAsync(_name, OverlapPolicy.Queue);

        await WriteAsync(store, write);

        (await store.OccurrencesAsync(_name))[1].Should().Be(waiting.Occurrence);
        (await store.LastOutcomeAsync(_name)).Should().BeNull("nothing ended");
        await store.MoveAsync(first, JobState.Succeeded);
        (await store.StartWaitingAsync()).Should().ContainSingle().Which.Occurrence.State.Should().Be(RecurringOccurrenceState.Started);
    }

    public static async Task AStopWriteThatLosesItsCompareAndSet_SkipsNothing_AndChangesNothingAsync(RecurringStore store, string write)
    {
        await store.StartedAsync(_name, OverlapPolicy.Queue, JobState.Processing);
        var waiting = await store.CreateAsync(_name, OverlapPolicy.Queue);
        var stale = await store.RecurringAsync(_name);
        await EditAsync(store, j => j with { Schedule = "30 * * * *" });
        var edited = await store.RecurringAsync(_name);

        var landed = await store.Store.ReplaceRecurringAsync(stale, After(stale, write), Ct);

        landed.Should().BeFalse("the job changed after it was read");
        (await store.RecurringAsync(_name)).Should().Be(edited);
        (await store.OccurrencesAsync(_name))[1].Should().Be(waiting.Occurrence, "the lost write skipped nothing");
        (await store.LastOutcomeAsync(_name)).Should().BeNull();
    }

    public static async Task AStopWrite_LeavesTheOccurrencesOfOtherRecurringJobsAloneAsync(RecurringStore store)
    {
        await store.StartedAsync(_name, OverlapPolicy.Queue, JobState.Processing);
        await store.CreateAsync(_name, OverlapPolicy.Queue);
        await store.StartedAsync("other-sync", OverlapPolicy.Queue, JobState.Processing);
        var other = await store.CreateAsync("other-sync", OverlapPolicy.Queue);

        await WriteAsync(store, "pause");

        (await store.OccurrencesAsync("other-sync"))[1].Should().Be(other.Occurrence);
        (await store.OccurrencesAsync(_name))[1].State.Should().Be(RecurringOccurrenceState.Skipped);
    }

    public static async Task AnOccurrenceThatWaitsAfterThePauseOrOrphaning_IsNotSkipped_AndStartsInItsTurnAsync(RecurringStore store, RecurringJobState state)
    {
        var first = await store.StartedAsync(_name, OverlapPolicy.Queue, JobState.Processing);
        await SetStateAsync(store, state);

        var waiting = await store.CreateAsync(_name, OverlapPolicy.Queue);

        waiting.Occurrence.State.Should().Be(RecurringOccurrenceState.Waiting, "a trigger now is allowed while the job is paused or orphaned");
        await store.MoveAsync(first, JobState.Succeeded);
        (await store.StartWaitingAsync()).Should().ContainSingle().Which.Occurrence.State.Should().Be(
            RecurringOccurrenceState.Started, "the skip applies to the occurrences waiting at the write");
    }

    public static async Task AWaitingOccurrenceOfANameNoLongerStored_IsSkippedAsRemovedByTheNextWaitingStart_EvenWithItsEarlierJobUnfinishedAsync(
        RecurringStore store)
    {
        var first = await store.StartedAsync(_name, OverlapPolicy.Queue, JobState.Processing, max: 2);
        await WriteAsync(store, "removal");

        // Two trigger nows whose writes landed after the removal, as when they read the job just before it.
        for (var i = 0; i < 2; i++)
        {
            (await store.TriggerAsync(Occurrence(_name, OverlapPolicy.Queue, max: 2))).Occurrence.State.Should().Be(RecurringOccurrenceState.Waiting);
        }

        await store.PassTimeAsync(TimeSpan.FromMinutes(1));
        var late = (await store.OccurrencesAsync(_name)).Skip(1).ToList();

        var (decisions, window) = await store.TimedAsync(() => store.StartWaitingAsync());

        decisions.Select(d => (d.Occurrence, d.Job)).Should().Equal(late.Select(
            o => (o with { State = RecurringOccurrenceState.Skipped, SkipReason = RecurringOccurrenceSkipReason.Removed }, (JobInfo?)null)));
        (await store.JobsAsync()).Should().ContainSingle().Which.Id.Should().Be(first, "nothing starts for a removed job");
        ShouldBeSkipOf(await store.LastOutcomeAsync(_name), late[1], RecurringOccurrenceSkipReason.Removed, window);
        (await store.StartWaitingAsync()).Should().BeEmpty("nothing is left waiting");
    }

    public static async Task AddingTheNameAgain_SkipsAsRemovedWhatALateTriggerLeftWaiting_SoItNeverStartsForTheNewJobAsync(RecurringStore store)
    {
        var first = await store.StartedAsync(_name, OverlapPolicy.Queue, JobState.Processing);
        await WriteAsync(store, "removal");
        await store.TriggerAsync(Occurrence(_name, OverlapPolicy.Queue));
        await store.PassTimeAsync(TimeSpan.FromMinutes(1));
        var late = (await store.OccurrencesAsync(_name))[1];

        var (added, window) = await store.TimedAsync(() => store.Store.AddRecurringJobAsync(Definition(_name, OverlapPolicy.Queue), Ct));

        added.Should().BeTrue();
        (await store.OccurrencesAsync(_name))[1].Should().Be(
            late with { State = RecurringOccurrenceState.Skipped, SkipReason = RecurringOccurrenceSkipReason.Removed });
        ShouldBeSkipOf(await store.LastOutcomeAsync(_name), late, RecurringOccurrenceSkipReason.Removed, window);
        await store.MoveAsync(first, JobState.Succeeded);
        (await store.StartWaitingAsync()).Should().BeEmpty("the new job's occurrences are its own");
    }

    public static async Task AnAddThatFindsTheNameTaken_SkipsNothingAsync(RecurringStore store)
    {
        await store.StartedAsync(_name, OverlapPolicy.Queue, JobState.Processing);
        var waiting = await store.CreateAsync(_name, OverlapPolicy.Queue);

        (await store.Store.AddRecurringJobAsync(Definition(_name, OverlapPolicy.Queue), Ct)).Should().BeFalse();

        (await store.OccurrencesAsync(_name))[1].Should().Be(waiting.Occurrence);
    }

    public static async Task AWaitingStartThatSkipsAsRemoved_StopsAtItsMaximum_AndTheNextCallSkipsTheRestAsync(RecurringStore store)
    {
        await store.StartedAsync(_name, OverlapPolicy.Queue, JobState.Processing, max: 3);
        await WriteAsync(store, "removal");
        for (var i = 0; i < 3; i++)
        {
            await store.TriggerAsync(Occurrence(_name, OverlapPolicy.Queue, max: 3));
        }

        (await store.StartWaitingAsync(maxCount: 2)).Should().HaveCount(2);
        (await store.StartWaitingAsync(maxCount: 2)).Should().ContainSingle();
        (await store.OccurrencesAsync(_name)).Skip(1).Should().HaveCount(3).And.OnlyContain(o => o.SkipReason == RecurringOccurrenceSkipReason.Removed);
    }

    public static async Task APauseRacingTheStartOfAWaitingOccurrence_EndsItStartedWithOneJob_OrSkippedAsPausedWithNoneAsync(
        RecurringStore store, IReadOnlyList<IJobStore> nodes, int rounds)
    {
        for (var round = 0; round < rounds; round++)
        {
            var name = $"sync-{round}";
            var first = await store.StartedAsync(name, OverlapPolicy.Queue, JobState.Processing);
            var waiting = await store.CreateAsync(name, OverlapPolicy.Queue);
            await store.MoveAsync(first, JobState.Succeeded);
            var read = await store.RecurringAsync(name);

            var (paused, started) = await RaceAsync(
                () => nodes[0].ReplaceRecurringAsync(read, After(read, "pause"), Ct), () => nodes[1].StartWaitingOccurrencesAsync(10, "node-b", Ct), round);

            paused.Should().BeTrue("round {0}: a waiting start does not change the recurring job", round);
            var occurrence = (await store.OccurrencesAsync(name))[1];
            var jobs = (await store.JobsAsync()).Where(j => j.Queue == name).ToList();
            if (occurrence.State == RecurringOccurrenceState.Started)
            {
                started.Should().ContainSingle("round {0}", round).Which.Occurrence.Id.Should().Be(waiting.Occurrence.Id);
                jobs.Should().HaveCount(2, "round {0}: the start landed first and enqueued one job", round);
                occurrence.JobId.Should().Be(jobs[1].Id);
            }
            else
            {
                (occurrence.State, occurrence.SkipReason, occurrence.JobId).Should().Be(
                    (RecurringOccurrenceState.Skipped, (RecurringOccurrenceSkipReason?)RecurringOccurrenceSkipReason.Paused, (JobId?)null), "round {0}", round);
                started.Should().BeEmpty("round {0}: the pause landed first, so nothing was left to start", round);
                jobs.Should().ContainSingle("round {0}", round);
            }
        }
    }

    public static async Task ARemovalOrOrphaningRacingATriggerNow_NeverLeavesItsOccurrenceToStartForAJobThatIsGoneAsync(
        RecurringStore store, IReadOnlyList<IJobStore> nodes, string write, RecurringOccurrenceSkipReason reason, int rounds)
    {
        for (var round = 0; round < rounds; round++)
        {
            var name = $"sync-{round}";
            var first = await store.StartedAsync(name, OverlapPolicy.Queue, JobState.Processing);
            var read = await store.RecurringAsync(name);

            var (stopped, decided) = await RaceAsync(
                () => nodes[0].ReplaceRecurringAsync(read, After(read, write), Ct),
                () => nodes[1].CreateOccurrenceAsync(Occurrence(name, OverlapPolicy.Queue), Trigger, Ct),
                round);

            stopped.Should().BeTrue("round {0}", round);
            decided.Occurrence.State.Should().Be(RecurringOccurrenceState.Waiting, "round {0}: the earlier job is unfinished", round);
            var occurrence = (await store.OccurrencesAsync(name))[1];
            if (occurrence.State == RecurringOccurrenceState.Skipped)
            {
                occurrence.SkipReason.Should().Be(reason, "round {0}: the trigger landed first and the {1} skipped its occurrence", round, write);
                continue;
            }

            // The trigger landed after the write: an orphaned job may be triggered now, a removed one has nothing to start.
            await store.MoveAsync(first, JobState.Succeeded);
            (await store.StartWaitingAsync()).Should().ContainSingle("round {0}", round).Which.Occurrence.State.Should().Be(
                write == "removal" ? RecurringOccurrenceState.Skipped : RecurringOccurrenceState.Started, "round {0}", round);
        }
    }

    /// <summary>
    /// Makes both calls at once, the write that stops the job after a short spin seeded by <paramref name="round"/>, so that
    /// on a store whose calls take microseconds each of them lands first in some rounds.
    /// </summary>
    private static async Task<(bool Stopped, T Other)> RaceAsync<T>(Func<Task<bool>> stop, Func<Task<T>> other, int round)
    {
        var spin = new Random(round).Next(2000);
        var results = await RaceGate.RunAsync<object?>(2, async caller =>
        {
            if (caller == 1)
            {
                return await other();
            }

            Thread.SpinWait(spin);
            return await stop();
        });
        return ((bool)results[0]!, (T)results[1]!);
    }

    private static void ShouldBeSkipOf(
        RecurringJobOutcome? outcome, RecurringOccurrence occurrence, RecurringOccurrenceSkipReason reason, StoreTimeWindow window)
    {
        outcome.Should().NotBeNull("the skip is recorded as the last outcome");
        outcome.Should().Be(new RecurringJobOutcome
        {
            Kind = RecurringJobOutcomeKind.Skipped,
            OccurrenceId = occurrence.Id,
            ScheduledFor = occurrence.ScheduledFor,
            SkipReason = reason,
            At = outcome!.At,
        });
        outcome.At.Should().BeOnOrAfter(window.Earliest).And.BeOnOrBefore(window.Latest, "the skip is recorded at the time of the write that made it");
    }

    /// <summary>Moves the active job into <paramref name="state"/>, before any occurrence waits, so the move skips none.</summary>
    private static async Task SetStateAsync(RecurringStore store, RecurringJobState state)
    {
        (await store.OccurrencesAsync(_name)).Should().NotContain(o => o.State == RecurringOccurrenceState.Waiting, "the check sets the state first");
        if (state != RecurringJobState.Active)
        {
            await WriteAsync(store, state == RecurringJobState.Paused ? "pause" : "orphaning");
        }
    }

    private static Task<bool> WriteAsync(RecurringStore store, string write) => EditAsync(store, read => After(read, write));

    private static async Task<bool> EditAsync(RecurringStore store, Func<RecurringJobRecord, RecurringJobRecord?> edit)
    {
        var read = await store.RecurringAsync(_name);
        var landed = await store.Store.ReplaceRecurringAsync(read, edit(read), Ct);
        landed.Should().BeTrue("nothing else writes the job");
        return landed;
    }

    /// <summary>The record a write of the kind leaves, or null for a removal.</summary>
    private static RecurringJobRecord? After(RecurringJobRecord read, string write) => write switch
    {
        "pause" => read with { State = RecurringJobState.Paused },
        "orphaning" => read with { State = RecurringJobState.Orphaned, StateBeforeOrphan = read.State },
        "removal" => null,
        "resume" => read with { State = RecurringJobState.Active },
        "restore" => read with { State = read.StateBeforeOrphan!.Value, StateBeforeOrphan = null },
        "edit" => read with { Schedule = "15 * * * *" },
        _ => throw new ArgumentOutOfRangeException(nameof(write), write, "Not a write the checks make."),
    };
}
