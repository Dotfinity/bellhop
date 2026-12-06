using Bellhop.Jobs;
using Bellhop.PostgreSql.Storage;
using Bellhop.Storage;

namespace Bellhop.PostgreSql.Tests.Jobs;

/// <summary>
/// Requeues of finished jobs with unique keys on the PostgreSQL store: a requeue of a job whose key another active job
/// holds is refused naming the holder and changes nothing, a bulk requeue skips and counts it, and requeues and creates
/// of one key racing from several nodes leave at most one active holder, the unique index deciding.
/// </summary>
public sealed class RequeueKeyStoreTests(PostgresServer server)
{
    private const string _key = "order-42";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static TheoryData<JobState, JobState> FinishedStatesUnderEveryActiveHolder()
    {
        var data = new TheoryData<JobState, JobState>();
        foreach (var state in PostgresJobs.FinishedStates)
        {
            foreach (var holder in PostgresJobs.ActiveStates)
            {
                data.Add(state, holder);
            }
        }

        return data;
    }

    public static TheoryData<JobState> FinishedStates => PostgresJobs.FinishedStates;

    [Theory]
    [Trait("Req", "INV-129")]
    [Trait("Req", "INV-100")]
    [Trait("Req", "TECH-44")]
    [MemberData(nameof(FinishedStatesUnderEveryActiveHolder))]
    public async Task Requeue_OfAFinishedJobWhoseKeyAnotherActiveJobHolds_IsRefused_NamingTheHolder(JobState state, JobState holderState)
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var finished = await PostgresJobs.InStateAsync(db, store, state, _key);
        var holder = await PostgresJobs.InStateAsync(db, store, holderState, _key);
        var (before, holderBefore) = (await store.GetJobAsync(finished, Ct), await store.GetJobAsync(holder, Ct));
        var transitions = (await store.GetJobHistoryAsync(finished, Ct))!.Count;

        var requeue = (await store.RequeueJobAsync(finished, "operator", null, Ct))!;

        (requeue.Outcome, requeue.PreviousState, requeue.KeyHolderId).Should().Be((JobRequeueOutcome.KeyHeld, state, (JobId?)holder));
        requeue.Job.Should().BeEquivalentTo(before);
        (await store.GetJobAsync(finished, Ct)).Should().BeEquivalentTo(before, "the job is unchanged, still finished");
        (await store.GetJobHistoryAsync(finished, Ct))!.Should().HaveCount(transitions);
        (await store.GetJobAsync(holder, Ct)).Should().BeEquivalentTo(holderBefore);
        (await store.RequeueJobAsync(finished, "operator", state, Ct))!.Outcome.Should().Be(JobRequeueOutcome.KeyHeld, "a required state that matches still finds the key held");
    }

    [Theory]
    [Trait("Req", "INV-129")]
    [Trait("Req", "INV-100")]
    [Trait("Req", "REQ-150")]
    [MemberData(nameof(FinishedStates))]
    public async Task RequeuedJobWithAKey_HoldsItAgain(JobState state)
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var first = await PostgresJobs.InStateAsync(db, store, state, _key);
        var second = await PostgresJobs.InStateAsync(db, store, state, _key);

        (await store.RequeueJobAsync(first, "operator", null, Ct))!.Outcome.Should().Be(JobRequeueOutcome.Requeued);

        var created = await store.CreateJobAsync(new NewJob("PlainJob", "{}", "default", uniqueKey: _key), "client", Ct);
        (created.Outcome, created.JobId).Should().Be((JobCreationOutcome.Duplicate, first), "the requeued job holds its key again");
        var refused = (await store.RequeueJobAsync(second, "operator", null, Ct))!;
        (refused.Outcome, refused.KeyHolderId).Should().Be((JobRequeueOutcome.KeyHeld, (JobId?)first));
    }

    [Fact]
    [Trait("Req", "REQ-142")]
    [Trait("Req", "INV-129")]
    [Trait("Req", "INV-100")]
    [Trait("Req", "TECH-44")]
    public async Task BulkRequeueThroughTheClient_SkipsADeadLetterWhoseKeyAnotherActiveJobHolds_LeavingItDeadLettered_AndCountsIt()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var keyed = await PostgresJobs.InStateAsync(db, store, JobState.DeadLettered, _key);
        var plain = await PostgresJobs.InStateAsync(db, store, JobState.DeadLettered);
        var holder = await PostgresJobs.InStateAsync(db, store, JobState.Enqueued, _key);
        var before = await store.GetJobAsync(keyed, Ct);
        await using var node = await JobNode.StartAsync(store, clock: await db.NowAsync());

        var result = await node.Client.RequeueDeadLetteredAsync(new DeadLetterFilter { Name = "PlainJob" }, Ct);

        result.Should().Be(new DeadLetterRequeueResult(1, 0, 1));
        (await store.GetJobAsync(keyed, Ct)).Should().BeEquivalentTo(before, "it stays dead-lettered, unchanged");
        (await store.GetJobAsync(plain, Ct))!.State.Should().Be(JobState.Enqueued);
        (await store.GetJobAsync(holder, Ct))!.State.Should().Be(JobState.Enqueued);
    }

    [Fact]
    [Trait("Req", "REQ-142")]
    [Trait("Req", "INV-100")]
    [Trait("Req", "TECH-44")]
    public async Task BulkRequeueOfTwoDeadLettersWithOneFreeKey_RequeuesOne_AndSkipsTheOther_WhichTheFirstNowHolds()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var first = await PostgresJobs.InStateAsync(db, store, JobState.DeadLettered, _key);
        var second = await PostgresJobs.InStateAsync(db, store, JobState.DeadLettered, _key);
        await using var node = await JobNode.StartAsync(store, clock: await db.NowAsync());

        var result = await node.Client.RequeueDeadLetteredAsync(new DeadLetterFilter { Name = "PlainJob" }, Ct);

        result.Should().Be(new DeadLetterRequeueResult(1, 0, 1));
        ((await store.GetJobAsync(first, Ct))!.State, (await store.GetJobAsync(second, Ct))!.State)
            .Should().Be((JobState.Enqueued, JobState.DeadLettered), "the bulk requeues in id order");
        (await node.Client.EnqueueAsync(new PlainJob("p", 1), new EnqueueOptions { UniqueKey = _key }, Ct))
            .Should().Be(new EnqueueResult(first, WasDuplicate: true));
    }

    [Fact]
    [Trait("Req", "INV-129")]
    [Trait("Req", "INV-100")]
    [Trait("Req", "TECH-44")]
    public async Task ARequeueThatLosesTheIndexToAHolderItCouldNotSee_RunsAgain_AndIsRefusedNamingThatHolder()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var finished = await PostgresJobs.InStateAsync(db, store, JobState.DeadLettered, _key);
        var before = await store.GetJobAsync(finished, Ct);
        await using var session = await db.OpenAsync();
        await using var inserting = await session.BeginTransactionAsync(Ct);
        var holder = await PostgresJobs.InsertActiveHolderAsync(session, inserting, _key);

        var requeue = Task.Run(() => store.RequeueJobAsync(finished, "operator", null, Ct), Ct);
        await Polling.UntilAsync(
            async () => await db.ScalarAsync<long>(
                "SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock'") > 0,
            "the requeue waits on the unique index for the session's uncommitted holder");
        await inserting.CommitAsync(Ct);
        var refused = (await requeue)!;

        (refused.Outcome, refused.PreviousState, PostgresJobs.Number(refused.KeyHolderId!))
            .Should().Be((JobRequeueOutcome.KeyHeld, JobState.DeadLettered, holder.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        (await store.GetJobAsync(finished, Ct)).Should().BeEquivalentTo(before, "the refused job is unchanged");
        (await store.GetJobHistoryAsync(finished, Ct))!.Should().NotContain(t => t.Reason == JobTransitionReason.Requeued);
        (await PostgresJobs.ActiveHoldersAsync(db, _key)).Should().Be(1);
    }

    [Fact]
    [Trait("Req", "INV-129")]
    [Trait("Req", "INV-100")]
    [Trait("Req", "REQ-141")]
    [Trait("Req", "TECH-44")]
    public async Task RequeuesOfTwoFinishedJobsWithOneKeyFromTwoNodesAtOnce_MakeOneActive_AndRefuseTheOtherUnchanged()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var setup = await db.CreateMigratedStoreAsync();
        await using var nodeA = await db.CreateMigratedStoreAsync();
        await using var nodeB = await db.CreateMigratedStoreAsync();
        PostgreSqlJobStore[] nodes = [nodeA, nodeB];
        for (var round = 0; round < 25; round++)
        {
            var key = $"order-{round}";
            JobId[] ids = [await PostgresJobs.InStateAsync(db, setup, JobState.DeadLettered, key), await PostgresJobs.InStateAsync(db, setup, JobState.Succeeded, key)];
            var before = new List<JobInfo?>();
            foreach (var id in ids)
            {
                before.Add(await setup.GetJobAsync(id, Ct));
            }

            using var barrier = new Barrier(2);
            var requeues = await Task.WhenAll(ids.Select((id, n) => Task.Run(
                () =>
                {
                    barrier.SignalAndWait(Ct);
                    return nodes[n].RequeueJobAsync(id, $"node-{n}", null, Ct);
                },
                Ct)));

            var won = requeues.Should().ContainSingle(r => r!.Outcome == JobRequeueOutcome.Requeued, $"round {round}").Subject!;
            var lost = requeues.Single(r => r!.Outcome != JobRequeueOutcome.Requeued)!;
            (lost.Outcome, lost.KeyHolderId).Should().Be((JobRequeueOutcome.KeyHeld, (JobId?)won.Job.Id), $"round {round}");
            (await setup.GetJobAsync(lost.Job.Id, Ct)).Should().BeEquivalentTo(before[Array.IndexOf(ids, lost.Job.Id)], $"round {round}: the losing job is unchanged");
            (await PostgresJobs.ActiveHoldersAsync(db, key)).Should().Be(1, $"round {round}");
        }
    }

    [Fact]
    [Trait("Req", "INV-129")]
    [Trait("Req", "INV-100")]
    [Trait("Req", "TECH-44")]
    public async Task RequeueRacingANewEnqueueWithTheKeyOnAnotherNode_LeavesOneActiveJobHoldingIt()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var requeuing = await db.CreateMigratedStoreAsync();
        await using var creating = await db.CreateMigratedStoreAsync();
        for (var round = 0; round < 25; round++)
        {
            var key = $"order-{round}";
            var finished = await PostgresJobs.InStateAsync(db, requeuing, JobState.DeadLettered, key);
            var before = await requeuing.GetJobAsync(finished, Ct);
            using var barrier = new Barrier(2);

            var requeue = Task.Run(() => { barrier.SignalAndWait(Ct); return requeuing.RequeueJobAsync(finished, "operator", null, Ct); }, Ct);
            var create = Task.Run(() => { barrier.SignalAndWait(Ct); return creating.CreateJobAsync(new NewJob("PlainJob", "{}", "default", uniqueKey: key), "client", Ct); }, Ct);
            var (requeued, created) = (await requeue, await create);

            (await PostgresJobs.ActiveHoldersAsync(db, key)).Should().Be(1, $"round {round}: one active job holds the key");
            if (requeued!.Outcome == JobRequeueOutcome.Requeued)
            {
                (created.Outcome, created.JobId).Should().Be((JobCreationOutcome.Duplicate, finished), $"round {round}");
            }
            else
            {
                (requeued.Outcome, requeued.KeyHolderId, created.Outcome)
                    .Should().Be((JobRequeueOutcome.KeyHeld, (JobId?)created.JobId, JobCreationOutcome.Created), $"round {round}");
                (await requeuing.GetJobAsync(finished, Ct)).Should().BeEquivalentTo(before, $"round {round}: the refused job is unchanged");
            }
        }
    }
}
