using Bellhop.Jobs;
using Bellhop.Scheduling;
using Bellhop.Storage;
using static Bellhop.PostgreSql.Tests.TestSupport.PostgresOccurrences;

namespace Bellhop.PostgreSql.Tests.Recurring;

/// <summary>
/// The PostgreSQL store skipping a recurring job's waiting occurrences in the same transaction that pauses, orphans or
/// removes it, and never in any other write; skipping the waiting occurrences of a name no longer stored instead of
/// starting them; and those writes racing a waiting start and a trigger now from another node.
/// </summary>
public sealed class StoppedOccurrenceStoreTests(PostgresServer server)
{
    private const string _name = "sync-crm";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static TheoryData<string, RecurringJobState, RecurringOccurrenceSkipReason> StopWrites => new()
    {
        { "pause", RecurringJobState.Active, RecurringOccurrenceSkipReason.Paused },
        { "orphaning", RecurringJobState.Active, RecurringOccurrenceSkipReason.Orphaned },
        { "orphaning", RecurringJobState.Paused, RecurringOccurrenceSkipReason.Orphaned },
        { "removal", RecurringJobState.Active, RecurringOccurrenceSkipReason.Removed },
        { "removal", RecurringJobState.Paused, RecurringOccurrenceSkipReason.Removed },
        { "removal", RecurringJobState.Orphaned, RecurringOccurrenceSkipReason.Removed },
    };

    public static TheoryData<string, RecurringJobState> OtherWrites => new()
    {
        { "resume", RecurringJobState.Paused },
        { "restore", RecurringJobState.Orphaned },
        { "edit", RecurringJobState.Active },
        { "edit", RecurringJobState.Paused },
    };

    [Theory]
    [Trait("Req", "REQ-237")]
    [Trait("Req", "REQ-214")]
    [Trait("Req", "REQ-231")]
    [Trait("Req", "TECH-45")]
    [MemberData(nameof(StopWrites))]
    public async Task AWriteThatStopsTheJob_SkipsEachWaitingOccurrence_WithItsReason_AndRecordsTheSkipAsTheLastOutcome(
        string write, RecurringJobState from, RecurringOccurrenceSkipReason reason)
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var occurrences = new PostgresOccurrences(db, store);
        var first = await occurrences.StartedAsync(_name, OverlapPolicy.Queue, JobState.Processing, max: 2);
        await SetStateAsync(occurrences, from);
        var waiting = new[] { await occurrences.CreateAsync(_name, OverlapPolicy.Queue, max: 2), await occurrences.CreateAsync(_name, OverlapPolicy.Queue, max: 2) };
        var jobs = await occurrences.JobsAsync();
        var now = await FrozenNow.InstallAsync(db);
        await using var frozen = now.CreateStore();

        await WriteAsync(new PostgresOccurrences(db, frozen), write);

        (await occurrences.OccurrencesAsync(_name)).Skip(1).Select(o => (o.Id, o.State, o.SkipReason, o.JobId)).Should().Equal(
            waiting.Select(w => (w.Occurrence.Id, RecurringOccurrenceState.Skipped, (RecurringOccurrenceSkipReason?)reason, (JobId?)null)));
        (await occurrences.JobsAsync()).Should().BeEquivalentTo(jobs, "no job is created or changed");
        (await occurrences.JobAsync(first)).State.Should().Be(JobState.Processing);
        var last = (await store.GetLastOutcomeAsync(_name, Ct))!;
        (last.Kind, last.OccurrenceId, last.ScheduledFor, last.JobId, last.SkipReason).Should().Be(
            (RecurringJobOutcomeKind.Skipped, waiting[1].Occurrence.Id, waiting[1].Occurrence.ScheduledFor, (JobId?)null, (RecurringOccurrenceSkipReason?)reason));
        last.At.Should().Be(now.At, "the skip is recorded at the database's now()");
        (await occurrences.StartWaitingAsync()).Should().BeEmpty("a skipped occurrence never starts");
    }

    [Theory]
    [Trait("Req", "REQ-237")]
    [MemberData(nameof(OtherWrites))]
    public async Task AWriteThatDoesNotStopTheJob_SkipsNothing_SoTheWaitingOccurrenceStillStartsInItsTurn(string write, RecurringJobState from)
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var occurrences = new PostgresOccurrences(db, store);
        var first = await occurrences.StartedAsync(_name, OverlapPolicy.Queue, JobState.Processing);
        await SetStateAsync(occurrences, from);
        var waiting = await occurrences.CreateAsync(_name, OverlapPolicy.Queue);

        await WriteAsync(occurrences, write);

        (await occurrences.OccurrencesAsync(_name))[1].Should().Be(waiting.Occurrence);
        (await store.GetLastOutcomeAsync(_name, Ct)).Should().BeNull("nothing ended");
        await occurrences.MoveAsync(first, JobState.Succeeded);
        (await occurrences.StartWaitingAsync()).Should().ContainSingle().Which.Occurrence.State.Should().Be(RecurringOccurrenceState.Started);
    }

    [Theory]
    [Trait("Req", "REQ-237")]
    [Trait("Req", "TECH-45")]
    [InlineData("pause")]
    [InlineData("orphaning")]
    [InlineData("removal")]
    public async Task AStopWriteThatLosesItsCompareAndSet_SkipsNothing_AndChangesNothing(string write)
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var occurrences = new PostgresOccurrences(db, store);
        await occurrences.StartedAsync(_name, OverlapPolicy.Queue, JobState.Processing);
        var waiting = await occurrences.CreateAsync(_name, OverlapPolicy.Queue);
        var stale = (await occurrences.RecurringAsync(_name))!;
        var edited = await EditAsync(occurrences, j => j with { Schedule = "30 * * * *" });

        var landed = await store.ReplaceRecurringAsync(stale, Stop(stale, write), Ct);

        landed.Should().BeFalse("the job changed after it was read");
        (await occurrences.RecurringAsync(_name)).Should().Be(edited);
        (await occurrences.OccurrencesAsync(_name))[1].Should().Be(waiting.Occurrence, "the lost write skipped nothing");
        (await store.GetLastOutcomeAsync(_name, Ct)).Should().BeNull();
    }

    [Fact]
    [Trait("Req", "REQ-237")]
    public async Task AStopWrite_LeavesTheOccurrencesOfOtherRecurringJobsAlone()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var occurrences = new PostgresOccurrences(db, store);
        await occurrences.StartedAsync(_name, OverlapPolicy.Queue, JobState.Processing);
        await occurrences.CreateAsync(_name, OverlapPolicy.Queue);
        await occurrences.StartedAsync("other-sync", OverlapPolicy.Queue, JobState.Processing);
        var other = await occurrences.CreateAsync("other-sync", OverlapPolicy.Queue);

        await WriteAsync(occurrences, "pause");

        (await occurrences.OccurrencesAsync("other-sync"))[1].Should().Be(other.Occurrence);
        (await occurrences.OccurrencesAsync(_name))[1].State.Should().Be(RecurringOccurrenceState.Skipped);
    }

    [Fact]
    [Trait("Req", "REQ-237")]
    [Trait("Req", "REQ-231")]
    public async Task AWaitingOccurrenceOfANameNoLongerStored_IsSkippedAsRemovedByTheNextWaitingStart_EvenWithItsEarlierJobUnfinished()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var occurrences = new PostgresOccurrences(db, store);
        var first = await occurrences.StartedAsync(_name, OverlapPolicy.Queue, JobState.Processing, max: 2);
        await WriteAsync(occurrences, "removal");

        // Two trigger nows whose writes landed after the removal, as when they read the job just before it.
        var late = new[]
        {
            await store.CreateOccurrenceAsync(Occurrence(_name, OverlapPolicy.Queue, max: 2), Trigger, Ct),
            await store.CreateOccurrenceAsync(Occurrence(_name, OverlapPolicy.Queue, max: 2), Trigger, Ct),
        };
        late.Select(d => d.Occurrence.State).Should().AllBeEquivalentTo(RecurringOccurrenceState.Waiting);

        var decisions = await occurrences.StartWaitingAsync();

        decisions.Select(d => (d.Occurrence.Id, d.Occurrence.State, d.Occurrence.SkipReason, d.Job)).Should().Equal(
            late.Select(d => (d.Occurrence.Id, RecurringOccurrenceState.Skipped, (RecurringOccurrenceSkipReason?)RecurringOccurrenceSkipReason.Removed, (JobInfo?)null)));
        (await occurrences.JobsAsync()).Should().ContainSingle().Which.Id.Should().Be(first, "nothing starts for a removed job");
        var last = (await store.GetLastOutcomeAsync(_name, Ct))!;
        (last.Kind, last.OccurrenceId, last.SkipReason).Should().Be(
            (RecurringJobOutcomeKind.Skipped, late[1].Occurrence.Id, (RecurringOccurrenceSkipReason?)RecurringOccurrenceSkipReason.Removed));
        (await occurrences.StartWaitingAsync()).Should().BeEmpty("nothing is left waiting");
    }

    [Fact]
    [Trait("Req", "REQ-237")]
    [Trait("Req", "REQ-231")]
    public async Task AddingTheNameAgain_SkipsAsRemovedWhatALateTriggerLeftWaiting_SoItNeverStartsForTheNewJob()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var occurrences = new PostgresOccurrences(db, store);
        var first = await occurrences.StartedAsync(_name, OverlapPolicy.Queue, JobState.Processing);
        await WriteAsync(occurrences, "removal");
        var late = await store.CreateOccurrenceAsync(Occurrence(_name, OverlapPolicy.Queue), Trigger, Ct);

        (await store.AddRecurringJobAsync(PostgresOccurrences.Recurring(_name, OverlapPolicy.Queue), Ct)).Should().BeTrue();

        (await occurrences.OccurrencesAsync(_name))[1].Should().Be(
            late.Occurrence with { State = RecurringOccurrenceState.Skipped, SkipReason = RecurringOccurrenceSkipReason.Removed });
        (await store.GetLastOutcomeAsync(_name, Ct))!.OccurrenceId.Should().Be(late.Occurrence.Id);
        await occurrences.MoveAsync(first, JobState.Succeeded);
        (await occurrences.StartWaitingAsync()).Should().BeEmpty("the new job's occurrences are its own");
        (await store.AddRecurringJobAsync(PostgresOccurrences.Recurring(_name, OverlapPolicy.Queue), Ct)).Should().BeFalse("an add that finds the name taken skips nothing");
    }

    [Fact]
    [Trait("Req", "REQ-237")]
    public async Task AWaitingStartThatSkipsAsRemoved_StopsAtItsMaximum_AndTheNextCallSkipsTheRest()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var occurrences = new PostgresOccurrences(db, store);
        await occurrences.StartedAsync(_name, OverlapPolicy.Queue, JobState.Processing, max: 3);
        await WriteAsync(occurrences, "removal");
        for (var i = 0; i < 3; i++)
        {
            await store.CreateOccurrenceAsync(Occurrence(_name, OverlapPolicy.Queue, max: 3), Trigger, Ct);
        }

        (await occurrences.StartWaitingAsync(maxCount: 2)).Should().HaveCount(2);
        (await occurrences.StartWaitingAsync(maxCount: 2)).Should().ContainSingle();
        (await occurrences.OccurrencesAsync(_name)).Skip(1).Should().OnlyContain(o => o.SkipReason == RecurringOccurrenceSkipReason.Removed);
    }

    [Fact]
    [Trait("Req", "REQ-237")]
    [Trait("Req", "REQ-224")]
    [Trait("Req", "REQ-214")]
    public async Task APauseRacingTheStartOfAWaitingOccurrenceOnAnotherNode_EndsItStartedWithOneJob_OrSkippedAsPausedWithNone()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        await using var other = await db.CreateMigratedStoreAsync();
        var occurrences = new PostgresOccurrences(db, store);
        for (var round = 0; round < 20; round++)
        {
            var name = $"sync-{round}";
            var first = await occurrences.StartedAsync(name, OverlapPolicy.Queue, JobState.Processing);
            var waiting = await occurrences.CreateAsync(name, OverlapPolicy.Queue);
            await occurrences.MoveAsync(first, JobState.Succeeded);
            var read = (await occurrences.RecurringAsync(name))!;
            using var barrier = new Barrier(2);

            var pause = Task.Run(() => { barrier.SignalAndWait(Ct); return store.ReplaceRecurringAsync(read, Stop(read, "pause"), Ct); }, Ct);
            var start = Task.Run(() => { barrier.SignalAndWait(Ct); return other.StartWaitingOccurrencesAsync(10, "node-b", Ct); }, Ct);
            var (paused, started) = (await pause, await start);

            paused.Should().BeTrue($"round {round}: a waiting start does not change the recurring job");
            var occurrence = (await occurrences.OccurrencesAsync(name))[1];
            var jobs = await db.ScalarAsync<long>($"SELECT count(*) FROM bellhop.jobs WHERE queue = '{name}'");
            if (occurrence.State == RecurringOccurrenceState.Started)
            {
                started.Should().ContainSingle($"round {round}").Which.Occurrence.Id.Should().Be(waiting.Occurrence.Id);
                jobs.Should().Be(2, $"round {round}: the start landed first and enqueued one job");
            }
            else
            {
                (occurrence.State, occurrence.SkipReason, occurrence.JobId).Should().Be(
                    (RecurringOccurrenceState.Skipped, (RecurringOccurrenceSkipReason?)RecurringOccurrenceSkipReason.Paused, (JobId?)null), $"round {round}");
                started.Should().BeEmpty($"round {round}: the pause landed first, so nothing was left to start");
                jobs.Should().Be(1, $"round {round}");
            }
        }
    }

    [Theory]
    [Trait("Req", "REQ-237")]
    [Trait("Req", "REQ-226")]
    [InlineData("removal", RecurringOccurrenceSkipReason.Removed)]
    [InlineData("orphaning", RecurringOccurrenceSkipReason.Orphaned)]
    public async Task ARemovalOrOrphaningRacingATriggerNowOnAnotherNode_NeverLeavesItsOccurrenceToStartForAJobThatIsGone(string write, RecurringOccurrenceSkipReason reason)
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        await using var other = await db.CreateMigratedStoreAsync();
        var occurrences = new PostgresOccurrences(db, store);
        for (var round = 0; round < 20; round++)
        {
            var name = $"sync-{round}";
            var first = await occurrences.StartedAsync(name, OverlapPolicy.Queue, JobState.Processing);
            var read = (await occurrences.RecurringAsync(name))!;
            using var barrier = new Barrier(2);

            var stop = Task.Run(() => { barrier.SignalAndWait(Ct); return store.ReplaceRecurringAsync(read, Stop(read, write), Ct); }, Ct);
            var trigger = Task.Run(() => { barrier.SignalAndWait(Ct); return other.CreateOccurrenceAsync(Occurrence(name, OverlapPolicy.Queue), Trigger, Ct); }, Ct);
            var (stopped, decided) = (await stop, await trigger);

            stopped.Should().BeTrue($"round {round}");
            decided.Occurrence.State.Should().Be(RecurringOccurrenceState.Waiting, $"round {round}: the earlier job is unfinished");
            var occurrence = (await occurrences.OccurrencesAsync(name))[1];
            if (occurrence.State == RecurringOccurrenceState.Skipped)
            {
                occurrence.SkipReason.Should().Be(reason, $"round {round}: the trigger landed first and the {write} skipped its occurrence");
                continue;
            }

            await occurrences.MoveAsync(first, JobState.Succeeded);
            var decisions = (await occurrences.StartWaitingAsync()).Where(d => d.Occurrence.RecurringJobName == name).ToList();
            decisions.Should().ContainSingle($"round {round}").Which.Occurrence.State.Should().Be(
                write == "removal" ? RecurringOccurrenceState.Skipped : RecurringOccurrenceState.Started, $"round {round}");
        }
    }

    /// <summary>Moves the stored job into <paramref name="state"/>, before any occurrence waits, so the move skips none.</summary>
    private static async Task SetStateAsync(PostgresOccurrences occurrences, RecurringJobState state)
    {
        switch (state)
        {
            case RecurringJobState.Paused:
                await EditAsync(occurrences, j => j with { State = RecurringJobState.Paused });
                break;
            case RecurringJobState.Orphaned:
                await EditAsync(occurrences, j => j with { State = RecurringJobState.Orphaned, StateBeforeOrphan = j.State });
                break;
        }
    }

    private static async Task<RecurringJobRecord?> EditAsync(PostgresOccurrences occurrences, Func<RecurringJobRecord, RecurringJobRecord?> edit)
    {
        var read = (await occurrences.RecurringAsync(_name))!;
        (await occurrences.Store.ReplaceRecurringAsync(read, edit(read), Ct)).Should().BeTrue("nothing else writes the job");
        return await occurrences.RecurringAsync(_name);
    }

    private static Task<RecurringJobRecord?> WriteAsync(PostgresOccurrences occurrences, string write) => EditAsync(occurrences, read => Stop(read, write));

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
