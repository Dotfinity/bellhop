using System.Globalization;
using Bellhop.Jobs;
using Bellhop.PostgreSql.Storage;
using Bellhop.Storage;
using Npgsql;

namespace Bellhop.PostgreSql.Tests.Batches;

/// <summary>
/// The removal of finished batches under concurrency on PostgreSQL, with two stores on one database: a requeue of a
/// member racing the removal, also committed while the removal's first statement runs; a member or batch row another
/// session holds; two nodes removing at once; the retention of jobs removing a succeeded batch's members at the same
/// time; and adds of continuations below the batch's continuations and members racing the removal. Each race runs many rounds behind a
/// start gate with seeded spins; the split is written to the test output, not asserted.
/// </summary>
public sealed class BatchRemovalRaceTests(PostgresServer server)
{
    private const int _rounds = 20;
    private const string _members = "members";
    private const string _children = "continuations";
    private const int _spin = 4_000;

    // Where one side nearly always came first, the other spins up to this instead, so that each race goes both ways in a
    // good share of its rounds.
    private const int _longSpin = 40_000;

    private static readonly TimeSpan _lease = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan _week = TimeSpan.FromDays(7);
    private static readonly TimeSpan _month = TimeSpan.FromDays(30);
    private static readonly TimeSpan _noDeadlock = Race.NoDeadlock;
    private static readonly JobFailure _failure = new("System.InvalidOperationException", "it failed", "at Somewhere()");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "REQ-192")]
    [Trait("Req", "REQ-141")]
    [Trait("Req", "REQ-188")]
    [Trait("Req", "TECH-37")]
    public async Task ARequeueOfAMemberRacingTheBatchsRemoval_EitherKeepsTheBatchWithEveryMember_OrFindsTheMemberGoneWithIt()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var nodeA = await db.CreateMigratedStoreAsync();
        await using var nodeB = db.CreateStore();
        var (kept, removed) = (0, 0);
        for (var round = 0; round < _rounds; round++)
        {
            var b = await FinishedBatchAsync(nodeA, completed: true);
            await AgeEverythingAsync(db);

            var (requeue, removals) = await Race.RunAsync(
                round,
                _spin,
                _longSpin,
                () => nodeB.RequeueJobAsync(b.Members[1], "node-b", JobState.DeadLettered, Ct),
                () => nodeA.RemoveExpiredBatchesAsync(_week, _week, _month, 100, "node-a", Ct));

            var batch = await nodeA.GetBatchAsync(b.Id, Ct);
            if (requeue is not null)
            {
                kept++;
                requeue.Outcome.Should().Be(JobRequeueOutcome.Requeued, $"round {round}");
                removals.Should().NotContain(r => r.Batch.Id == b.Id, $"round {round}: a batch whose member was requeued is not removed");
                (batch?.State).Should().Be(BatchState.Completed, $"round {round}");
                (await nodeA.GetJobAsync(b.Members[0], Ct)).Should().NotBeNull($"round {round}: the kept batch keeps every member");
                (await nodeA.GetJobAsync(b.Members[1], Ct))!.State.Should().Be(JobState.Enqueued, $"round {round}");
                (await nodeA.GetJobAsync(b.OnSucceeded, Ct))!.State.Should().Be(JobState.Awaiting, $"round {round}");
                (await nodeA.RemoveExpiredBatchesAsync(_week, _week, _month, 100, "node-a", Ct)).Should().NotContain(
                    r => r.Batch.Id == b.Id, $"round {round}: nor by a later call, while the member is unfinished");
            }
            else
            {
                removed++;
                removals.Select(r => r.Batch.Id).Should().Contain(b.Id, $"round {round}: the member is gone only with its batch");
                batch.Should().BeNull($"round {round}");
                (await nodeA.GetJobAsync(b.Members[0], Ct)).Should().BeNull($"round {round}");
                var last = (await nodeA.GetJobHistoryAsync(b.OnSucceeded, Ct))![^1];
                (last.To, last.Reason).Should().Be((JobState.Cancelled, JobTransitionReason.BatchRemoved), $"round {round}");
            }
        }

        TestContext.Current.TestOutputHelper?.WriteLine($"the requeue kept the batch in {kept} rounds, the removal took it first in {removed}");
    }

    [Fact]
    [Trait("Req", "REQ-192")]
    [Trait("Req", "REQ-141")]
    [Trait("Req", "TECH-37")]
    public async Task ARequeueCommittedWhileTheRemovalsFirstStatementRuns_KeepsItsBatch_AsTheRemovalDecidesAgainOnceItsRowsAreLocked()
    {
        const int seeds = 5_000;
        const int seedSize = 4;
        await using var db = await server.CreateDatabaseAsync();
        await using var nodeA = await db.CreateMigratedStoreAsync();
        await using var nodeB = db.CreateStore();

        // Many finished batches ahead of the target, so the statement locks thousands of member rows before the target's
        // last member, which is the requeued one: a requeue that starts once the statement runs commits before then.
        var succeeded = (int)JobState.Succeeded;
        await db.ExecuteAsync(FormattableString.Invariant(
            $"""
            INSERT INTO bellhop.batches (name, state, member_count, created_at)
            SELECT 'seed', {(int)BatchState.Succeeded}, {seedSize}, now() - interval '40 days' FROM generate_series(1, {seeds});
            INSERT INTO bellhop.jobs (name, queue, priority, state, payload, created_at, max_attempts, retry_delay_ticks, timeout_ticks, batch_id)
            SELECT 'PlainJob', 'seed', 0, {succeeded}, '{"{}"}', now() - interval '40 days', 5, ARRAY[]::bigint[], 0, b.id
            FROM bellhop.batches AS b, generate_series(1, {seedSize});
            INSERT INTO bellhop.job_transitions (job_id, from_state, to_state, at, node, reason)
            SELECT id, NULL, {succeeded}, now() - interval '40 days', 'seed', 0 FROM bellhop.jobs;
            ANALYZE bellhop.jobs;
            ANALYZE bellhop.batches;
            ANALYZE bellhop.job_transitions;
            """));
        var b = await FinishedBatchAsync(nodeA, completed: true);
        await AgeEverythingAsync(db);

        var removal = Task.Run(() => nodeA.RemoveExpiredBatchesAsync(_week, _week, _month, 1_000_000, "node-a", Ct), Ct);
        await Polling.UntilAsync(
            async () => await db.ScalarAsync<long>(
                "SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND pid <> pg_backend_pid() AND state = 'active' AND query LIKE '%row_number() OVER (ORDER BY id)%'") == 1,
            "the removal's first statement runs");
        var requeue = await nodeB.RequeueJobAsync(b.Members[1], "node-b", JobState.DeadLettered, Ct);
        var requeuedWhileRunning = !removal.IsCompleted;
        var removals = await removal.WaitAsync(_noDeadlock, Ct);

        (requeue?.Outcome, requeuedWhileRunning).Should().Be(
            (JobRequeueOutcome.Requeued, true), "the requeue committed while the removal's first statement ran, before it locked the member");
        removals.Should().HaveCount(seeds, "every seeded batch goes");
        removals.Should().NotContain(r => r.Batch.Id == b.Id, "the batch whose member was requeued after the statement's snapshot is kept");
        (await nodeA.GetBatchAsync(b.Id, Ct))!.State.Should().Be(BatchState.Completed);
        (await nodeA.GetJobAsync(b.Members[0], Ct)).Should().NotBeNull("the kept batch keeps every member");
        (await nodeA.GetJobAsync(b.Members[1], Ct))!.State.Should().Be(JobState.Enqueued);
        (await nodeA.GetJobAsync(b.OnSucceeded, Ct))!.State.Should().Be(JobState.Awaiting);
    }

    [Theory]
    [Trait("Req", "REQ-192")]
    [Trait("Req", "TECH-37")]
    [InlineData("member")]
    [InlineData("batch")]
    public async Task ABatchWhoseRowOrMemberAnotherSessionHolds_IsLeftForALaterCall_WithoutWaiting_AndTheOthersAreRemoved(string held)
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var target = await FinishedBatchAsync(store, completed: true);
        var other = await FinishedBatchAsync(store, completed: false);
        await AgeEverythingAsync(db);
        var row = held == "member"
            ? $"bellhop.jobs WHERE id = {PostgresJobs.Number(target.Members[1])}"
            : $"bellhop.batches WHERE id = {PostgresJobs.Number(new JobId(target.Id))}";

        await using (var session = await db.OpenAsync())
        {
            // As a delete of the member, or a member's finish that locked the batch, would hold it.
            await using var holding = await session.BeginTransactionAsync(Ct);
            await using (var hold = new NpgsqlCommand($"SELECT 1 FROM {row} FOR UPDATE", session, holding))
            {
                await hold.ExecuteNonQueryAsync(Ct);
            }

            var removals = await store.RemoveExpiredBatchesAsync(_week, _week, _month, 100, "cleaner", Ct).WaitAsync(TimeSpan.FromSeconds(10), Ct);

            removals.Select(r => r.Batch.Id).Should().Equal([other.Id], "the held batch is skipped, not waited for");
            (await store.GetJobAsync(target.Members[0], Ct)).Should().NotBeNull("nothing of the held batch is removed");
            await holding.RollbackAsync(Ct);
        }

        (await store.RemoveExpiredBatchesAsync(_week, _week, _month, 100, "cleaner", Ct)).Select(r => r.Batch.Id)
            .Should().Equal([target.Id], "a later call takes it once it is free");
    }

    [Fact]
    [Trait("Req", "REQ-192")]
    [Trait("Req", "TECH-37")]
    public async Task AFirstBatchLargerThanTheCallWithAHeldMember_IsSkipped_AndTheSameCallRemovesTheNextBatchThatQualifies()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var held = await FinishedBatchAsync(store, completed: true);
        var next = await FinishedBatchAsync(store, completed: false);
        await AgeEverythingAsync(db);

        await using (var session = await db.OpenAsync())
        {
            await using var holding = await session.BeginTransactionAsync(Ct);
            await using (var hold = new NpgsqlCommand(
                $"SELECT 1 FROM bellhop.jobs WHERE id = {PostgresJobs.Number(held.Members[1])} FOR UPDATE", session, holding))
            {
                await hold.ExecuteNonQueryAsync(Ct);
            }

            // One member a call: the held batch's two exceed it, so a call that took it would take it alone.
            var removals = await store.RemoveExpiredBatchesAsync(_week, _week, _month, 1, "cleaner", Ct).WaitAsync(TimeSpan.FromSeconds(10), Ct);

            removals.Select(r => r.Batch.Id).Should().Equal([next.Id], "the call moves past the batch it cannot lock whole");
            (await store.GetBatchAsync(held.Id, Ct)).Should().NotBeNull();
            (await store.GetJobAsync(held.Members[0], Ct)).Should().NotBeNull("nothing of the held batch is removed");
            await holding.RollbackAsync(Ct);
        }

        (await store.RemoveExpiredBatchesAsync(_week, _week, _month, 1, "cleaner", Ct)).Select(r => r.Batch.Id)
            .Should().Equal([held.Id], "a later call takes it once it is free");
    }

    [Fact]
    [Trait("Req", "REQ-192")]
    [Trait("Req", "REQ-188")]
    [Trait("Req", "TECH-37")]
    public async Task TwoNodesRemovingAtOnce_RemoveEachBatchOnce_CancelEachContinuationOnce_WithoutADeadlock()
    {
        const int batches = 12;
        await using var db = await server.CreateDatabaseAsync();
        await using var nodeA = await db.CreateMigratedStoreAsync();
        await using var nodeB = db.CreateStore();
        var byNode = new Dictionary<string, int>(StringComparer.Ordinal) { ["node-a"] = 0, ["node-b"] = 0 };
        for (var round = 0; round < _rounds / 2; round++)
        {
            var created = new List<Finished>();
            for (var i = 0; i < batches; i++)
            {
                created.Add(await FinishedBatchAsync(nodeA, completed: i % 2 == 0));
            }

            await AgeEverythingAsync(db);

            async Task<List<BatchRemoval>> DrainAsync(PostgreSqlJobStore store, string node)
            {
                var drained = new List<BatchRemoval>();
                while (await store.RemoveExpiredBatchesAsync(_week, _week, _month, 3, node, Ct) is { Count: > 0 } removals)
                {
                    drained.AddRange(removals);
                }

                return drained;
            }

            var (a, b) = await Race.RunAsync(round, _spin, _spin, () => DrainAsync(nodeA, "node-a"), () => DrainAsync(nodeB, "node-b"));

            // A node stops at a call that found nothing it could lock; the other may have held the last batch then.
            var rest = await DrainAsync(nodeA, "node-a");
            var all = a.Concat(b).Concat(rest).ToList();
            all.Select(r => r.Batch.Id).Should().BeEquivalentTo(created.Select(c => c.Id), $"round {round}: each batch is removed once, by one node");
            all.SelectMany(r => r.Members.Select(m => m.Id)).Should().OnlyHaveUniqueItems().And.HaveCount(batches * 2);
            var cancelled = all.SelectMany(r => r.Continuations.Jobs.Select(j => j.Id)).ToList();
            cancelled.Should().OnlyHaveUniqueItems($"round {round}").And.BeEquivalentTo(
                created.Where(c => c.Completed).SelectMany(c => new[] { c.OnSucceeded, c.Own }), $"round {round}: what awaited a removed batch or member is cancelled once");
            byNode["node-a"] += a.Count + rest.Count;
            byNode["node-b"] += b.Count;
            (await db.ScalarAsync<long>("SELECT count(*) FROM bellhop.batches")).Should().Be(0, $"round {round}");
            (await db.ScalarAsync<long>($"SELECT count(*) FROM bellhop.jobs WHERE state = {(int)JobState.Awaiting}")).Should().Be(0, $"round {round}");
        }

        TestContext.Current.TestOutputHelper?.WriteLine($"node-a removed {byNode["node-a"]} batches, node-b {byNode["node-b"]}");
    }

    [Fact]
    [Trait("Req", "REQ-192")]
    [Trait("Req", "REQ-145")]
    [Trait("Req", "TECH-37")]
    public async Task RetentionOfASucceededBatchsMembers_RacingTheBatchsRemoval_RemovesEachMemberOnce_AndTheBatchOnce()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var nodeA = await db.CreateMigratedStoreAsync();
        await using var nodeB = db.CreateStore();
        var (withMembers, afterTheirMembers) = (0, 0);
        for (var round = 0; round < _rounds; round++)
        {
            var b = await FinishedBatchAsync(nodeA, completed: false);
            await AgeEverythingAsync(db);

            var (jobs, batches) = await Race.RunAsync(
                round,
                _longSpin,
                _spin,
                () => nodeA.RemoveExpiredJobsAsync(_week, _week, _month, 100, "node-a", Ct),
                () => nodeB.RemoveExpiredBatchesAsync(_week, _week, _month, 100, "node-b", Ct));

            var removedJobs = new List<JobId>(jobs.Jobs.Select(j => j.Id));
            var removedBatches = new List<BatchRemoval>(batches);
            removedJobs.AddRange((await nodeA.RemoveExpiredJobsAsync(_week, _week, _month, 100, "node-a", Ct)).Jobs.Select(j => j.Id));
            removedBatches.AddRange(await nodeB.RemoveExpiredBatchesAsync(_week, _week, _month, 100, "node-b", Ct));

            removedBatches.Select(r => r.Batch.Id).Should().Equal([b.Id], $"round {round}: the batch is removed once");
            var byBatch = removedBatches.Single().Members.Select(m => m.Id).ToList();
            _ = byBatch.Count > 0 ? withMembers++ : afterTheirMembers++;
            removedJobs.Where(b.Members.Contains).Concat(byBatch).Should().BeEquivalentTo(
                b.Members, $"round {round}: each member is removed once, by retention or with its batch");
            foreach (var member in b.Members)
            {
                (await nodeA.GetJobAsync(member, Ct)).Should().BeNull($"round {round}");
            }
        }

        TestContext.Current.TestOutputHelper?.WriteLine(
            $"the batch went with members in {withMembers} rounds, after retention had removed them in {afterTheirMembers}");
    }

    [Fact]
    [Trait("Req", "REQ-188")]
    [Trait("Req", "REQ-192")]
    [Trait("Req", "REQ-175")]
    [Trait("Req", "INV-138")]
    [Trait("Req", "LIV-102")]
    [Trait("Req", "TECH-37")]
    public async Task AddsBelowABatchContinuationAMembersContinuationAndAMember_RacingTheBatchsRemoval_AreCancelledWithItOrStoreNothing()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var nodeA = await db.CreateMigratedStoreAsync();
        await using var nodeB = db.CreateStore();
        var (cascaded, resolvedAtAdd, refused) = (0, 0, 0);
        for (var round = 0; round < _rounds; round++)
        {
            var b = await FinishedBatchAsync(nodeA, completed: true);
            await AgeEverythingAsync(db);
            JobId[] parents = [b.OnSucceeded, b.Own, b.Members[1]];
            var random = new Random(round);
            var spins = new[] { random.Next(_longSpin), random.Next(_longSpin), random.Next(_longSpin), random.Next(_spin) };
            using var start = new ManualResetEventSlim();

            var adds = parents.Select((parent, i) => Task.Run(
                () =>
                {
                    start.Wait(Ct);
                    Thread.SpinWait(spins[i]);
                    // OnSuccess, which a dead-lettered parent leaves awaiting, so every add the removal does not refuse awaits first.
                    return nodeB.CreateContinuationAsync(Child(parent), ContinuationCondition.OnSuccess, "node-b", Ct);
                },
                Ct)).ToArray();
            var removal = Task.Run(
                () =>
                {
                    start.Wait(Ct);
                    Thread.SpinWait(spins[3]);
                    return nodeA.RemoveExpiredBatchesAsync(_week, _week, _month, 100, "node-a", Ct);
                },
                Ct);
            start.Set();
            await Task.WhenAll([.. adds, removal]).WaitAsync(_noDeadlock, Ct);

            if (await nodeA.GetBatchAsync(b.Id, Ct) is not null)
            {
                // The removal skipped the batch while an add held its member; the next call, a pass later, takes it.
                (await nodeA.RemoveExpiredBatchesAsync(_week, _week, _month, 100, "node-a", Ct)).Select(r => r.Batch.Id).Should().Equal([b.Id], $"round {round}");
            }

            for (var i = 0; i < parents.Length; i++)
            {
                var creation = await adds[i];
                var stored = await db.ScalarAsync<long>(
                    $"SELECT count(*) FROM bellhop.jobs WHERE parent_id = '{parents[i].Value}' AND id <> {PostgresJobs.Number(b.Own)}");
                if (creation is null)
                {
                    refused++;
                    parents[i].Should().Be(b.Members[1], $"round {round}: only an add to the removed member can find its parent gone");
                    stored.Should().Be(0, $"round {round}: a refused add stores nothing");
                    continue;
                }

                stored.Should().Be(1, $"round {round}");
                var history = (await nodeA.GetJobHistoryAsync(creation.JobId, Ct))!;
                history[^1].To.Should().Be(JobState.Cancelled, $"round {round}: the continuation added below {parents[i]} goes with the removal's cancellation");
                _ = history.Count == 1 ? resolvedAtAdd++ : cascaded++;
            }

            (await db.ScalarAsync<long>($"SELECT count(*) FROM bellhop.jobs WHERE state = {(int)JobState.Awaiting}"))
                .Should().Be(0, $"round {round}: nothing awaits a removed batch or member, nor below them");
        }

        TestContext.Current.TestOutputHelper?.WriteLine(
            $"{cascaded} adds were cancelled by the removal's cascade, {resolvedAtAdd} were cancelled as they were added, {refused} were refused");
    }

    private static NewJob Member(int maxAttempts = 5) => new("PlainJob", "{}", _members, maxAttempts: maxAttempts);

    private static NewJob Child(JobId? parentId = null) => new("PlainJob", "{}", _children, parentId: parentId);

    /// <summary>
    /// A batch of two members, both finished: the first succeeded, the second succeeded or, for a completed batch,
    /// dead-lettered. It has an OnBatchSucceeded continuation and the second member an OnSuccess one of its own, both
    /// still awaiting in a completed batch.
    /// </summary>
    private static async Task<Finished> FinishedBatchAsync(PostgreSqlJobStore store, bool completed)
    {
        var creation = await store.CreateBatchAsync(
            new NewBatch("finished", [Member(), Member(1)], [new NewBatchContinuation(Child(), ContinuationCondition.OnBatchSucceeded)]), "client", Ct);
        var members = creation.Members.Select(c => c.JobId).ToList();
        var own = (await store.CreateContinuationAsync(Child(members[1]), ContinuationCondition.OnSuccess, "client", Ct))!.JobId;
        foreach (var (member, i) in members.Select((m, i) => (m, i)))
        {
            var claim = (await store.ClaimJobByIdAsync(member, "runner", _lease, Ct)).Claimed!;
            _ = completed && i == 1
                ? await store.EndRunAsync(member, claim.LeaseToken, "runner", RunOutcome.Failed(_failure, null, JobTransitionReason.AttemptsExhausted), Ct)
                : await store.EndRunAsync(member, claim.LeaseToken, "runner", RunOutcome.Succeeded(), Ct);
        }

        (await store.GetBatchAsync(creation.BatchId!, Ct))!.State.Should().Be(completed ? BatchState.Completed : BatchState.Succeeded);
        return new Finished(creation.BatchId!, members, creation.Continuations[0].JobId, own, completed);
    }

    /// <summary>Moves every stored time back 40 days, past each state's retention.</summary>
    private static async Task AgeEverythingAsync(TestDatabase db)
    {
        await db.ExecuteAsync("UPDATE bellhop.job_transitions SET at = at - interval '40 days'");
        await db.ExecuteAsync("UPDATE bellhop.jobs SET created_at = created_at - interval '40 days'");
    }

    /// <summary>A finished batch: its id, its two members, its OnBatchSucceeded continuation and the second member's own.</summary>
    private sealed record Finished(string Id, IReadOnlyList<JobId> Members, JobId OnSucceeded, JobId Own, bool Completed);
}
