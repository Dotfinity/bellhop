using System.Collections.Concurrent;
using System.Globalization;
using Bellhop.Jobs;
using Bellhop.PostgreSql.Storage;
using Bellhop.Storage;
using Npgsql;

namespace Bellhop.PostgreSql.Tests.Batches;

/// <summary>
/// Batches under concurrency on PostgreSQL, with two stores on one database as two nodes would have: the last two members
/// finishing at once, a member's delete racing the other member's finish, lease recovery ending members of several
/// batches while their other members finish, batches created while two nodes claim, and a creation whose session is cut
/// or whose write fails part way. Each race runs many rounds behind a start gate, with a seeded spin on each side so
/// both orders happen; the split is written to the test output, not asserted, as it depends on the machine's load.
/// </summary>
public sealed class BatchRaceTests(PostgresServer server)
{
    private const int _rounds = 30;
    private const string _members = "members";
    private const string _children = "continuations";

    // The most a side spins after the start gate. A delete does one more round trip before it reaches the batch, so the
    // finish racing it spins longer.
    private const int _spin = 4_000;
    private const int _deleteRaceFinishSpin = 40_000;
    private const int _cancelRaceSpin = 40_000;

    private static readonly TimeSpan _lease = TimeSpan.FromMinutes(1);

    private static readonly TimeSpan _noDeadlock = Race.NoDeadlock;

    private static readonly JobFailure _failure = new("System.InvalidOperationException", "it failed", "at Somewhere()");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [Trait("Req", "REQ-179")]
    [Trait("Req", "REQ-180")]
    [Trait("Req", "REQ-181")]
    [Trait("Req", "SCN-114")]
    [Trait("Req", "TECH-37")]
    [InlineData("Succeeded", "Succeeded")]
    [InlineData("SucceededWithResult", "SucceededWithResult")]
    [InlineData("SucceededWithResult", "Succeeded")]
    [InlineData("DeadLettered", "DeadLettered")]
    [InlineData("Cancelled", "Cancelled")]
    [InlineData("CancelledRun", "Cancelled")]
    [InlineData("Succeeded", "DeadLettered")]
    [InlineData("CancelledRun", "Succeeded")]
    public async Task TheLastTwoMembersFinishingAtOnceOnTwoNodes_MoveTheBatchOnce_AndReleaseEachContinuationOnce(string firstEnd, string secondEnd)
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var nodeA = await db.CreateMigratedStoreAsync();
        await using var nodeB = db.CreateStore();
        var succeeds = Succeeds(firstEnd) && Succeeds(secondEnd);

        // An operator's cancel takes one more round trip than a run's end, so a run's end racing it spins longer.
        var firstSpin = secondEnd == "Cancelled" && firstEnd != "Cancelled" ? _cancelRaceSpin : _spin;
        var moved = new Dictionary<string, int>(StringComparer.Ordinal) { ["node-a"] = 0, ["node-b"] = 0 };
        for (var round = 0; round < _rounds; round++)
        {
            var batch = await CreateAsync(nodeA, [Member(1), Member(1)], ContinuationCondition.OnBatchSucceeded, ContinuationCondition.OnBatchCompleted);
            var (onSucceeded, onCompleted) = (batch.Continuations[0].JobId, batch.Continuations[1].JobId);
            var first = await PrepareEndAsync(nodeA, "node-a", batch.Members[0].JobId, firstEnd);
            var second = await PrepareEndAsync(nodeB, "node-b", batch.Members[1].JobId, secondEnd);

            var (a, b) = await Race.RunAsync(round, firstSpin, _spin, first, second);

            var expected = succeeds ? BatchState.Succeeded : BatchState.Completed;
            (await nodeA.GetBatchAsync(batch.BatchId!, Ct))!.State.Should().Be(expected, $"round {round}");
            var writes = new[] { ("node-a", a), ("node-b", b) };
            var mover = writes.Should().ContainSingle(w => w.Item2.Batches.Count > 0, $"round {round}: exactly one write moves the batch").Which;
            mover.Item2.Batches.Should().ContainSingle().Which.State.Should().Be(expected, $"round {round}");
            moved[mover.Item1]++;

            IReadOnlyList<JobId> released = succeeds ? [onSucceeded, onCompleted] : [onCompleted];
            mover.Item2.Jobs.Select(j => j.Id).Should().BeEquivalentTo(released, $"round {round}: the write that moved the batch released its continuations");
            writes.Single(w => w.Item1 != mover.Item1).Item2.Jobs.Should().BeEmpty($"round {round}: the other write released nothing");
            foreach (var id in released)
            {
                (await nodeA.GetJobHistoryAsync(id, Ct))!.Select(t => (t.From, t.To, t.Reason, t.Node)).Should().Equal(
                    [(null, JobState.Awaiting, JobTransitionReason.Created, "client"),
                        (JobState.Awaiting, JobState.Enqueued, succeeds ? JobTransitionReason.BatchSucceeded : JobTransitionReason.BatchCompleted, mover.Item1)],
                    $"round {round}: continuation {id} is enqueued once, by the node whose write moved the batch");
            }

            if (!succeeds)
            {
                (await nodeA.GetJobAsync(onSucceeded, Ct))!.State.Should().Be(JobState.Awaiting, $"round {round}: a completed batch can still succeed");
            }
        }

        TestContext.Current.TestOutputHelper?.WriteLine($"node-a's write moved the batch in {moved["node-a"]} rounds, node-b's in {moved["node-b"]}");
    }

    [Theory]
    [Trait("Req", "REQ-180")]
    [Trait("Req", "REQ-181")]
    [Trait("Req", "REQ-188")]
    [Trait("Req", "REQ-144")]
    [Trait("Req", "TECH-37")]
    [InlineData("Succeeded")]
    [InlineData("DeadLettered")]
    public async Task AMembersDeleteRacingTheOtherMembersFinish_CompletesTheBatchOnce_AndCancelsTheDeletedMembersContinuation(string otherEnd)
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var nodeA = await db.CreateMigratedStoreAsync();
        await using var nodeB = db.CreateStore();
        var (byFinish, byDelete) = (0, 0);
        for (var round = 0; round < _rounds; round++)
        {
            var batch = await CreateAsync(nodeA, [Member(), Member(1)], ContinuationCondition.OnBatchSucceeded, ContinuationCondition.OnBatchCompleted);
            var (deleted, finished) = (batch.Members[0].JobId, batch.Members[1].JobId);
            var (onSucceeded, onCompleted) = (batch.Continuations[0].JobId, batch.Continuations[1].JobId);
            var own = (await nodeA.CreateContinuationAsync(Child(deleted), ContinuationCondition.OnSuccess, "client", Ct))!.JobId;
            var finish = await PrepareEndAsync(nodeA, "node-a", finished, otherEnd);

            var (finishing, deletion) = await Race.RunAsync(
                round,
                _deleteRaceFinishSpin,
                _spin,
                finish,
                async () => (await nodeB.DeleteJobAsync(deleted, "node-b", Ct))!);

            (await nodeA.GetBatchAsync(batch.BatchId!, Ct))!.State.Should().Be(BatchState.Completed, $"round {round}: a deleted member counts as finished and not succeeded");
            deletion.Job.State.Should().Be(JobState.Enqueued);
            var writes = new[] { ("node-a", finishing), ("node-b", deletion.Continuations) };
            var mover = writes.Should().ContainSingle(w => w.Item2.Batches.Count > 0, $"round {round}: exactly one write moves the batch").Which;
            _ = mover.Item1 == "node-a" ? byFinish++ : byDelete++;
            mover.Item2.Jobs.Select(j => j.Id).Should().Contain(onCompleted, $"round {round}");
            (await nodeA.GetJobHistoryAsync(onCompleted, Ct))!.Select(t => (t.To, t.Reason, t.Node)).Should().Equal(
                [(JobState.Awaiting, JobTransitionReason.Created, "client"), (JobState.Enqueued, JobTransitionReason.BatchCompleted, mover.Item1)],
                $"round {round}: released once, by the write that moved the batch");
            (await nodeA.GetJobAsync(onSucceeded, Ct))!.State.Should().Be(JobState.Awaiting, $"round {round}");

            deletion.Continuations.Jobs.Select(j => j.Id).Should().Contain(own, $"round {round}: the delete cancels the deleted member's own continuation");
            var last = (await nodeA.GetJobHistoryAsync(own, Ct))![^1];
            (last.To, last.Reason, last.Node).Should().Be((JobState.Cancelled, JobTransitionReason.ParentRemoved, "node-b"), $"round {round}");
        }

        TestContext.Current.TestOutputHelper?.WriteLine($"the finish moved the batch in {byFinish} rounds, the delete in {byDelete}");
    }

    [Fact]
    [Trait("Req", "REQ-180")]
    [Trait("Req", "REQ-181")]
    [Trait("Req", "TECH-37")]
    public async Task LeaseRecoveryDeadLetteringMembersOfSeveralBatches_WhileTheirOtherMembersSucceedOnAnotherNode_CompletesEachBatchOnce()
    {
        const int batches = 6;
        await using var db = await server.CreateDatabaseAsync();
        await using var nodeA = await db.CreateMigratedStoreAsync();
        await using var nodeB = db.CreateStore();
        var (byRecovery, bySuccess) = (0, 0);
        for (var round = 0; round < _rounds / 3; round++)
        {
            var created = new List<BatchCreation>();
            var successes = new List<Func<Task<ResolvedContinuations>>>();
            for (var i = 0; i < batches; i++)
            {
                var batch = await CreateAsync(nodeA, [Member(1), Member()], ContinuationCondition.OnBatchCompleted);
                created.Add(batch);
                await nodeA.ClaimJobByIdAsync(batch.Members[0].JobId, "lost-node", _lease, Ct);
                await db.MoveBackAsync(batch.Members[0].JobId, "lease_expires_at", 120);
                successes.Add(await PrepareEndAsync(nodeB, "node-b", batch.Members[1].JobId, "Succeeded"));
            }

            var (recovery, succeeded) = await Race.RunAsync(
                round,
                _spin,
                _spin,
                () => nodeA.RecoverExpiredLeasesAsync(100, "node-a", Ct),
                async () =>
                {
                    var writes = new List<ResolvedContinuations>();
                    foreach (var success in successes)
                    {
                        writes.Add(await success());
                    }

                    return writes;
                });

            recovery.Should().HaveCount(batches, $"round {round}: every lost member is dead-lettered in one call");
            var moves = recovery.Continuations.Batches.Concat(succeeded.SelectMany(w => w.Batches)).ToList();
            moves.Select(m => m.Id).Should().BeEquivalentTo(created.Select(c => c.BatchId), $"round {round}: each batch is moved once, by one of the writes");
            moves.Should().OnlyContain(m => m.State == BatchState.Completed);
            byRecovery += recovery.Continuations.Batches.Count;
            bySuccess += succeeded.Sum(w => w.Batches.Count);
            foreach (var batch in created)
            {
                var continuation = batch.Continuations[0].JobId;
                (await nodeA.GetBatchAsync(batch.BatchId!, Ct))!.State.Should().Be(BatchState.Completed, $"round {round}");
                (await nodeA.GetJobHistoryAsync(continuation, Ct))!.Count(t => t.To == JobState.Enqueued)
                    .Should().Be(1, $"round {round}: the continuation of batch {batch.BatchId} is released once");
            }
        }

        TestContext.Current.TestOutputHelper?.WriteLine($"recovery moved {byRecovery} batches, the other node's successes {bySuccess}");
    }

    [Fact]
    [Trait("Req", "REQ-177")]
    [Trait("Req", "REQ-179")]
    [Trait("Req", "TECH-37")]
    public async Task BatchesCreatedWhileWorkersOnTwoNodesClaimAndSucceedTheirMembers_AreNeverClaimedOrReadInPart()
    {
        const int count = 60;
        const int size = 4;
        const int continuations = 2;
        await using var db = await server.CreateDatabaseAsync();
        await using var nodeA = await db.CreateMigratedStoreAsync();
        await using var nodeB = db.CreateStore();
        var violations = new ConcurrentQueue<string>();
        var claimed = new ConcurrentQueue<JobId>();
        var created = new List<BatchCreation>();
        using var stop = new CancellationTokenSource();
        var reads = 0;

        async Task ClaimAsync(PostgreSqlJobStore store, string node)
        {
            var claim = new JobClaim(node, [_members], ["PlainJob"], _lease);
            while (true)
            {
                var stopping = stop.IsCancellationRequested;
                var job = await store.ClaimJobAsync(claim, Ct);
                if (job is null)
                {
                    if (stopping)
                    {
                        return;
                    }

                    continue;
                }

                claimed.Enqueue(job.Job.Id);
                var batch = job.Job.BatchId is { } id ? await store.GetBatchAsync(id, Ct) : null;
                var stored = job.Job.BatchId is { } b
                    ? await db.ScalarAsync<long>(FormattableString.Invariant($"SELECT count(*) FROM bellhop.jobs WHERE batch_id = {long.Parse(b, CultureInfo.InvariantCulture)}"))
                    : 0;
                if (batch is null || batch.MemberCount != size || stored != size + continuations)
                {
                    violations.Enqueue($"{node} claimed {job.Job.Id} of batch {job.Job.BatchId} ({batch?.MemberCount} members) while {stored} of its jobs were stored");
                }

                await store.EndRunAsync(job.Job.Id, job.LeaseToken, node, RunOutcome.Succeeded(), Ct);
            }
        }

        var firstRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task ReadAsync()
        {
            // One statement, so one snapshot: a batch it sees has every job of its own, and every job it sees has its batch.
            do
            {
                await using var connection = await db.OpenAsync();
                await using var command = new NpgsqlCommand(
                    """
                    SELECT coalesce(b.id, j.batch_id), b.member_count, count(j.id) FILTER (WHERE j.continuation_condition IS NULL), count(j.id)
                    FROM bellhop.batches AS b
                    FULL JOIN bellhop.jobs AS j ON j.batch_id = b.id
                    GROUP BY coalesce(b.id, j.batch_id), b.member_count
                    """,
                    connection);
                await using var reader = await command.ExecuteReaderAsync(Ct);
                while (await reader.ReadAsync(Ct))
                {
                    var memberCount = reader.IsDBNull(1) ? (int?)null : reader.GetInt32(1);
                    if (memberCount != size || reader.GetInt64(2) != size || reader.GetInt64(3) != size + continuations)
                    {
                        violations.Enqueue($"a reader saw batch {reader.GetInt64(0)} with member count {memberCount}, {reader.GetInt64(2)} members and {reader.GetInt64(3)} jobs");
                    }
                }

                Interlocked.Increment(ref reads);
                firstRead.TrySetResult();
            }
            while (!stop.IsCancellationRequested);
        }

        var workers = new[] { Task.Run(() => ClaimAsync(nodeA, "node-a"), Ct), Task.Run(() => ClaimAsync(nodeB, "node-b"), Ct), Task.Run(ReadAsync, Ct) };
        await firstRead.Task.WaitAsync(_noDeadlock, Ct);
        for (var i = 0; i < count; i++)
        {
            created.Add(await CreateAsync(
                i % 2 == 0 ? nodeA : nodeB,
                [.. Enumerable.Range(0, size).Select(_ => Member())],
                ContinuationCondition.OnBatchSucceeded,
                ContinuationCondition.OnBatchCompleted));
        }

        await Polling.UntilAsync(
            async () => await db.ScalarAsync<long>($"SELECT count(*) FROM bellhop.batches WHERE state = {(int)BatchState.Succeeded}") == count,
            "the workers succeeded every member");
        await stop.CancelAsync();
        await Task.WhenAll(workers).WaitAsync(_noDeadlock, Ct);

        violations.Should().BeEmpty();
        claimed.Should().BeEquivalentTo(created.SelectMany(c => c.Members.Select(m => m.JobId)), "each member is claimed once, by one node");
        foreach (var continuation in created.SelectMany(c => c.Continuations.Select(m => m.JobId)))
        {
            (await nodeA.GetJobHistoryAsync(continuation, Ct))!.Select(t => (t.To, t.Reason)).Should().Equal(
                [(JobState.Awaiting, JobTransitionReason.Created), (JobState.Enqueued, JobTransitionReason.BatchSucceeded)],
                "continuation {0} is released once, by the success of its batch's last member", continuation);
        }

        reads.Should().BePositive();
        TestContext.Current.TestOutputHelper?.WriteLine($"{reads} reads while {count} batches were created and run");
    }

    [Theory]
    [Trait("Req", "REQ-177")]
    [Trait("Req", "TECH-37")]
    [InlineData(0)]
    [InlineData(2)]
    [InlineData(4)]
    public async Task ABatchWhoseSessionIsCutBeforeItCommits_StoresNoBatchAndNoJob_HoweverFarItGot(int blockedEntry)
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        await RowFault.InstallAsync(db);

        // Three members, then two continuations; the blocked entry holds a key another session's uncommitted job holds.
        var entries = Enumerable.Range(0, 5).Select(i => i == blockedEntry ? "held" : null).ToList();
        var batch = Batch(entries);
        await using (var holder = await db.OpenAsync())
        {
            await using var holding = await holder.BeginTransactionAsync(Ct);
            await PostgresJobs.InsertActiveHolderAsync(holder, holding, "held");
            var creating = Task.Run(() => store.CreateBatchAsync(batch, "client", Ct), Ct);
            var pid = await BlockedBehindAsync(db, holder.ProcessID);
            (await RowFault.RowsReachedAsync(db)).Should().Be(
                1 + blockedEntry + 1, "the holder's row, then each entry up to the blocked one, are written in the batch's transaction before it waits");
            (await db.ScalarAsync<bool>(FormattableString.Invariant($"SELECT backend_xid IS NOT NULL FROM pg_stat_activity WHERE pid = {pid}")))
                .Should().BeTrue("the batch's row is written before its members");

            await db.TerminateAsync(pid);

            await FluentActions.Awaiting(() => creating).Should().ThrowAsync<NpgsqlException>("the batch's session ended before its commit");
            await holding.RollbackAsync(Ct);
        }

        await ShouldStoreNothingAsync(db);
        var again = await store.CreateBatchAsync(batch, "client", Ct);
        (again.State, again.Members.Concat(again.Continuations).All(c => c.Outcome == JobCreationOutcome.Created))
            .Should().Be((BatchState.Open, true), "the cut batch left no job and no key behind, and the store recovers its pool");
    }

    [Theory]
    [Trait("Req", "REQ-177")]
    [Trait("Req", "TECH-37")]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    public async Task ABatchWhoseWriteFailsAfterPartOfItWasWritten_StoresNoBatchAndNoJob(int failAt)
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        await RowFault.InstallAsync(db);
        await RowFault.FailAtAsync(db, failAt);
        var batch = Batch([null, null, null, null, null]);

        var failed = await FluentActions.Awaiting(() => store.CreateBatchAsync(batch, "client", Ct)).Should().ThrowAsync<PostgresException>();

        failed.Which.SqlState.Should().Be(RowFault.SqlState);
        (await RowFault.RowsReachedAsync(db)).Should().Be(failAt, $"the batch wrote {failAt - 1} of its jobs, members first, before the fault");
        await ShouldStoreNothingAsync(db);
        await RowFault.FailAtAsync(db, null);
        (await store.CreateBatchAsync(batch, "client", Ct)).State.Should().Be(BatchState.Open);
    }

    /// <summary>Three members and two continuations, each holding the key given for it.</summary>
    private static NewBatch Batch(IReadOnlyList<string?> keys) =>
        new(
            "nightly",
            [.. keys.Take(3).Select(key => Member(key: key))],
            [new NewBatchContinuation(Child(key: keys[3]), ContinuationCondition.OnBatchSucceeded),
                new NewBatchContinuation(Child(key: keys[4]), ContinuationCondition.OnBatchCompleted)]);

    private static NewJob Member(int maxAttempts = 5, string? key = null) =>
        new("PlainJob", "{}", _members, maxAttempts: maxAttempts, uniqueKey: key, duplicatePolicy: DuplicatePolicy.Error);

    private static NewJob Child(JobId? parentId = null, string? key = null) =>
        new("PlainJob", "{}", _children, parentId: parentId, uniqueKey: key, duplicatePolicy: DuplicatePolicy.Error);

    private static bool Succeeds(string end) => end.StartsWith("Succeeded", StringComparison.Ordinal);

    private static async Task<BatchCreation> CreateAsync(PostgreSqlJobStore store, IReadOnlyList<NewJob> members, params ContinuationCondition[] conditions)
    {
        var creation = await store.CreateBatchAsync(
            new NewBatch("raced", members, [.. conditions.Select(c => new NewBatchContinuation(Child(), c))]), "client", Ct);
        creation.BatchId.Should().NotBeNull();
        return creation;
    }

    /// <summary>Puts the enqueued member where the end starts from, as <paramref name="node"/>; the call that ends it.</summary>
    private static async Task<Func<Task<ResolvedContinuations>>> PrepareEndAsync(PostgreSqlJobStore store, string node, JobId id, string end)
    {
        if (end == "Cancelled")
        {
            return async () => (await store.CancelJobAsync(id, node, Ct))!.Continuations;
        }

        var claim = (await store.ClaimJobByIdAsync(id, node, _lease, Ct)).Claimed!;
        switch (end)
        {
            case "Succeeded":
                return async () => (await store.EndRunAsync(id, claim.LeaseToken, node, RunOutcome.Succeeded(), Ct))!.Continuations;
            case "SucceededWithResult":
                return async () => (await store.EndRunAsync(id, claim.LeaseToken, node, RunOutcome.Succeeded(result: StoredResult.Of("42")), Ct))!.Continuations;
            case "DeadLettered":
                return async () => (await store.EndRunAsync(id, claim.LeaseToken, node, RunOutcome.Failed(_failure, null, JobTransitionReason.AttemptsExhausted), Ct))!.Continuations;
            default:
                (await store.CancelJobAsync(id, "operator", Ct))!.Job.CancellationRequested.Should().BeTrue();
                return async () => (await store.EndRunAsync(id, claim.LeaseToken, node, RunOutcome.Cancelled(), Ct))!.Continuations;
        }
    }

    private static async Task ShouldStoreNothingAsync(TestDatabase db)
    {
        (await db.ScalarAsync<long>("SELECT count(*) FROM bellhop.batches")).Should().Be(0, "no batch row is left");
        (await db.ScalarAsync<long>("SELECT count(*) FROM bellhop.jobs")).Should().Be(0, "no member or continuation is left");
        (await db.ScalarAsync<long>("SELECT count(*) FROM bellhop.job_transitions")).Should().Be(0);
    }

    /// <summary>Waits until a session of the database waits for a lock that <paramref name="holderPid"/> holds; its pid.</summary>
    private static async Task<int> BlockedBehindAsync(TestDatabase db, int holderPid)
    {
        int? blocked = null;
        await Polling.UntilAsync(
            async () =>
            {
                await using var connection = await db.OpenAsync();
                await using var command = new NpgsqlCommand(
                    "SELECT pid FROM pg_stat_activity WHERE datname = current_database() AND $1 = ANY(pg_blocking_pids(pid))", connection);
                command.Parameters.AddWithValue(holderPid);
                blocked = (int?)await command.ExecuteScalarAsync(Ct);
                return blocked is not null;
            },
            "a session waits on a lock that the given session holds");
        return blocked!.Value;
    }
}
