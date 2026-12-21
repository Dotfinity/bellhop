using System.Collections.Concurrent;
using System.Globalization;
using Bellhop.Jobs;
using Bellhop.PostgreSql.Storage;
using Bellhop.Storage;
using Npgsql;
using static Bellhop.Storage.Conformance.Checks.ContinuationStoreChecks;

namespace Bellhop.PostgreSql.Tests.Continuations;

/// <summary>
/// Continuations and chains under concurrency on PostgreSQL, with two stores on one database as two nodes would have:
/// adds racing their parent's outcome, its deletion and its removal by retention, chains created while two nodes claim,
/// and a chain whose session is cut before it commits. Each race runs many rounds behind a start gate, with a seeded
/// spin on each side so both orders happen.
/// </summary>
public sealed class ContinuationRaceTests(PostgresServer server)
{
    private const int _rounds = 20;
    private const string _parents = "parents";
    private const string _children = "continuations";

    // The most a side spins after the start gate. Where one side nearly always came first, it spins longer, so that each
    // race goes both ways in a good share of its rounds.
    private const int _spin = 4_000;
    private const int _removalSpin = 20_000;
    private const int _cancelRaceAddSpin = 100_000;
    private const int _middleCancelSpin = 100_000;

    private static readonly TimeSpan _lease = TimeSpan.FromMinutes(1);

    // Far longer than any round takes; reaching it means two writes waited on each other.
    private static readonly TimeSpan _noDeadlock = TimeSpan.FromSeconds(30);

    private static readonly JobFailure _failure = new("System.InvalidOperationException", "it failed", "at Somewhere()");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static NewJob Parent(int maxAttempts = 5) => new("PlainJob", "{}", _parents, maxAttempts: maxAttempts);

    private static NewJob Child(JobId? parentId = null, string payload = "{}", string? uniqueKey = null) =>
        new("PlainJob", payload, _children, parentId: parentId, uniqueKey: uniqueKey);

    [Theory]
    [Trait("Req", "REQ-175")]
    [Trait("Req", "REQ-171")]
    [Trait("Req", "REQ-172")]
    [Trait("Req", "REQ-173")]
    [Trait("Req", "REQ-174")]
    [Trait("Req", "LIV-102")]
    [Trait("Req", "TECH-37")]
    [InlineData("Succeeded")]
    [InlineData("DeadLettered")]
    [InlineData("DeadLetteredByRecovery")]
    [InlineData("CancelledByOperator")]
    [InlineData("CancelledWhileProcessing")]
    public async Task AddsOfEachConditionRacingTheParentsOutcomeOnAnotherNode_LeaveNoContinuationAwaitingThatARuleResolves(string outcome)
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var nodeA = await db.CreateMigratedStoreAsync();
        await using var nodeB = db.CreateStore();
        var (resolvedAtAdd, resolvedByParent) = (0, 0);
        for (var round = 0; round < _rounds; round++)
        {
            var (parent, finish) = await PrepareAsync(db, nodeA, outcome);
            var addSpin = outcome == "CancelledByOperator" ? _cancelRaceAddSpin : _spin;
            var random = new Random(round);
            var spins = new[] { random.Next(addSpin), random.Next(addSpin), random.Next(addSpin), random.Next(_spin) };
            using var start = new ManualResetEventSlim();

            var adds = Conditions.Select((condition, i) => Task.Run(
                () =>
                {
                    start.Wait(Ct);
                    Thread.SpinWait(spins[i]);
                    return nodeB.CreateContinuationAsync(Child(parent), condition, "node-b", Ct);
                },
                Ct)).ToArray();
            var finishing = Task.Run(
                () =>
                {
                    start.Wait(Ct);
                    Thread.SpinWait(spins[3]);
                    return finish();
                },
                Ct);
            start.Set();
            await Task.WhenAll([.. adds, finishing]).WaitAsync(_noDeadlock, Ct);

            if ((await nodeA.GetJobAsync(parent, Ct))!.State == JobState.Processing)
            {
                // The recovery pass skipped the parent while an add held it; the next pass, a PollInterval later, takes it back.
                outcome.Should().Be("DeadLetteredByRecovery", $"round {round}");
                (await nodeA.RecoverExpiredLeasesAsync(10, "node-a", Ct)).Select(j => j.Id).Should().Equal(parent);
            }

            var parentState = (await nodeA.GetJobAsync(parent, Ct))!.State;
            parentState.Should().Be(outcome.StartsWith("Cancelled", StringComparison.Ordinal) ? JobState.Cancelled
                : outcome == "Succeeded" ? JobState.Succeeded : JobState.DeadLettered, $"round {round}");
            for (var i = 0; i < adds.Length; i++)
            {
                var condition = Conditions[i];
                var creation = (await adds[i])!;
                creation.Outcome.Should().Be(JobCreationOutcome.Created, $"round {round}, {condition}");
                var expected = Expected(parentState, condition)?.State ?? JobState.Awaiting;
                var child = (await nodeB.GetJobAsync(creation.JobId, Ct))!;
                (child.State, child.ParentId, child.ContinuationCondition).Should().Be(
                    (expected, (JobId?)parent, (ContinuationCondition?)condition),
                    $"round {round}: a {condition} continuation of a {parentState} parent is {expected}, whichever write came first");
                var history = (await nodeB.GetJobHistoryAsync(creation.JobId, Ct))!;
                if (creation.State == expected)
                {
                    history.Should().ContainSingle($"round {round}: resolved as it was added").Which.Node.Should().Be("node-b");
                    resolvedAtAdd++;
                }
                else
                {
                    creation.State.Should().Be(JobState.Awaiting, $"round {round}");
                    history.Select(t => (t.From, t.To, t.Node)).Should().Equal(
                        [(null, JobState.Awaiting, "node-b"), (JobState.Awaiting, expected, "node-a")],
                        $"round {round}: added first, then resolved by the parent's write");
                    resolvedByParent++;
                }
            }
        }

        TestContext.Current.TestOutputHelper?.WriteLine($"{resolvedAtAdd} continuations were resolved as they were added, {resolvedByParent} by the parent's write");
    }

    [Fact]
    [Trait("Req", "REQ-175")]
    [Trait("Req", "REQ-173")]
    [Trait("Req", "REQ-176")]
    [Trait("Req", "TECH-37")]
    public async Task AddsToAnAwaitingStepInTheMiddleOfAChain_RacingACancelOfTheChainsRoot_AreCancelledByTheCascade()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var nodeA = await db.CreateMigratedStoreAsync();
        await using var nodeB = db.CreateStore();
        var (addedBefore, addedAfter) = (0, 0);
        for (var round = 0; round < _rounds; round++)
        {
            var steps = (await nodeA.CreateChainAsync([Child(), Child(), Child(), Child()], "client", Ct)).Select(c => c.JobId).ToList();
            var target = steps[1 + (round % 3)];
            var random = new Random(round);
            var spins = new[] { random.Next(_cancelRaceAddSpin), random.Next(_cancelRaceAddSpin), random.Next(_cancelRaceAddSpin), random.Next(_spin) };
            using var start = new ManualResetEventSlim();

            var adds = Conditions.Select((condition, i) => Task.Run(
                () =>
                {
                    start.Wait(Ct);
                    Thread.SpinWait(spins[i]);
                    return nodeB.CreateContinuationAsync(Child(target), condition, "node-b", Ct);
                },
                Ct)).ToArray();
            var cancel = Task.Run(
                () =>
                {
                    start.Wait(Ct);
                    Thread.SpinWait(spins[3]);
                    return nodeA.CancelJobAsync(steps[0], "operator", Ct);
                },
                Ct);
            start.Set();
            await Task.WhenAll([.. adds, cancel]).WaitAsync(_noDeadlock, Ct);

            (await cancel)!.Changed.Should().BeTrue($"round {round}");
            var added = new List<JobId>();
            foreach (var add in adds)
            {
                var creation = (await add)!;
                creation.Outcome.Should().Be(JobCreationOutcome.Created, $"round {round}");
                added.Add(creation.JobId);
                _ = creation.State == JobState.Cancelled ? addedAfter++ : addedBefore++;
            }

            foreach (var id in steps.Concat(added))
            {
                var job = (await nodeB.GetJobAsync(id, Ct))!;
                job.State.Should().Be(JobState.Cancelled, $"round {round}: job {id} is below the cancelled root, added before the cancel or after it");
            }

            var last = (await nodeB.GetJobHistoryAsync(added[0], Ct))![^1];
            last.Reason.Should().Be(JobTransitionReason.ParentCancelled, $"round {round}");
        }

        (await db.ScalarAsync<long>($"SELECT count(*) FROM bellhop.jobs WHERE state = {(int)JobState.Awaiting}"))
            .Should().Be(0, "every add landed under a cancelled step, so none is left awaiting");
        TestContext.Current.TestOutputHelper?.WriteLine($"{addedBefore} continuations were added before the cancel, {addedAfter} after it");
    }

    [Theory]
    [Trait("Req", "INV-138")]
    [Trait("Req", "REQ-144")]
    [Trait("Req", "REQ-145")]
    [Trait("Req", "TECH-37")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AddsRacingTheParentsDeletionOrRemovalByRetention_EitherStoreTheContinuationOrStoreNothing(bool byRetention)
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var nodeA = await db.CreateMigratedStoreAsync();
        await using var nodeB = db.CreateStore();
        var day = TimeSpan.FromDays(1);
        var answers = new List<(JobId Parent, ContinuationCondition Condition, JobCreation? Creation)>();
        var refused = 0;
        for (var round = 0; round < _rounds; round++)
        {
            var parent = await PostgresJobs.InStateAsync(db, nodeA, JobState.Succeeded);
            if (byRetention)
            {
                var number = PostgresJobs.Number(parent);
                await db.ExecuteAsync($"UPDATE bellhop.job_transitions SET at = at - interval '2 days' WHERE job_id = {number}");
                await db.ExecuteAsync($"UPDATE bellhop.jobs SET created_at = created_at - interval '2 days' WHERE id = {number}");
            }

            var random = new Random(round);
            var spins = new[] { random.Next(_spin), random.Next(_spin), random.Next(_spin), random.Next(_removalSpin) };
            using var start = new ManualResetEventSlim();

            var adds = Conditions.Select((condition, i) => Task.Run(
                () =>
                {
                    start.Wait(Ct);
                    Thread.SpinWait(spins[i]);
                    return nodeB.CreateContinuationAsync(Child(parent), condition, "node-b", Ct);
                },
                Ct)).ToArray();
            var removal = Task.Run(
                async () =>
                {
                    start.Wait(Ct);
                    Thread.SpinWait(spins[3]);
                    return byRetention
                        ? (await nodeA.RemoveExpiredJobsAsync(day, day, day, 100, "cleaner", Ct)).Jobs.Select(j => j.Id).ToList()
                        : [(await nodeA.DeleteJobAsync(parent, "operator", Ct))!.Job.Id];
                },
                Ct);
            start.Set();
            await Task.WhenAll([.. adds, removal]).WaitAsync(_noDeadlock, Ct);

            if (!(await removal).Contains(parent))
            {
                // The retention pass skipped the parent while an add held it; the next pass removes it.
                byRetention.Should().BeTrue($"round {round}: a delete waits for the add");
                (await nodeA.RemoveExpiredJobsAsync(day, day, day, 100, "cleaner", Ct)).Jobs.Select(j => j.Id).Should().Contain(parent);
            }

            (await nodeA.GetJobAsync(parent, Ct)).Should().BeNull($"round {round}");
            for (var i = 0; i < adds.Length; i++)
            {
                var creation = await adds[i];
                answers.Add((parent, Conditions[i], creation));
                if (creation is null)
                {
                    refused++;
                    continue;
                }

                var expected = Expected(JobState.Succeeded, Conditions[i])!.Value.State;
                (creation.Outcome, creation.State).Should().Be(
                    (JobCreationOutcome.Created, (JobState?)expected), $"round {round}: stored while its succeeded parent still existed");
            }
        }

        var stored = await PostgresJobs.AllAsync(db, nodeB);
        foreach (var group in answers.GroupBy(a => a.Parent))
        {
            stored.Where(j => j.ParentId == group.Key).Select(j => j.Id).Should().BeEquivalentTo(
                group.Where(a => a.Creation is not null).Select(a => a.Creation!.JobId),
                "every continuation stored for parent {0} is one a call returned, so no refused call stored anything", group.Key);
            foreach (var (_, condition, creation) in group.Where(a => a.Creation is not null))
            {
                var job = stored.Single(j => j.Id == creation!.JobId);
                (job.ContinuationCondition, job.Queue).Should().Be(((ContinuationCondition?)condition, _children));
            }
        }

        TestContext.Current.TestOutputHelper?.WriteLine($"{refused} of {answers.Count} adds were refused");
    }

    [Fact]
    [Trait("Req", "REQ-176")]
    [Trait("Req", "TECH-37")]
    public async Task ChainsCreatedWhileWorkersOnTwoNodesClaim_AreNeverClaimedOrReadInPart()
    {
        const int chains = 60;
        const int length = 4;
        await using var db = await server.CreateDatabaseAsync();
        await using var nodeA = await db.CreateMigratedStoreAsync();
        await using var nodeB = db.CreateStore();
        var violations = new ConcurrentQueue<string>();
        var claimed = new ConcurrentQueue<JobId>();
        var created = new List<JobId>();
        using var stop = new CancellationTokenSource();
        var reads = 0;

        async Task ClaimAsync(PostgreSqlJobStore store, string node)
        {
            var claim = new JobClaim(node, [_children], ["PlainJob"], _lease);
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
                var below = await db.ScalarAsync<long>(
                    $"""
                    WITH RECURSIVE below AS (
                        SELECT id FROM bellhop.jobs WHERE id = {PostgresJobs.Number(job.Job.Id)}
                        UNION ALL
                        SELECT j.id FROM bellhop.jobs AS j JOIN below AS b ON j.parent_id = lpad(b.id::text, 19, '0')
                    )
                    SELECT count(*) FROM below
                    """);
                if (job.Job.ParentId is not null || below != length)
                {
                    violations.Enqueue($"{node} claimed {job.Job.Id} with parent {job.Job.ParentId} while {below} of its chain's {length} steps were stored");
                }
            }
        }

        var firstRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task ReadAsync()
        {
            // At least once, and the chains start only after the first read, so the reader runs while they are created.
            do
            {
                await using var connection = await db.OpenAsync();
                await using var command = new NpgsqlCommand("SELECT payload, count(*) FROM bellhop.jobs GROUP BY payload", connection);
                await using var reader = await command.ExecuteReaderAsync(Ct);
                while (await reader.ReadAsync(Ct))
                {
                    if (reader.GetInt64(1) != length)
                    {
                        violations.Enqueue($"a reader saw {reader.GetInt64(1)} steps of chain {reader.GetString(0)}");
                    }
                }

                Interlocked.Increment(ref reads);
                firstRead.TrySetResult();
            }
            while (!stop.IsCancellationRequested);
        }

        var workers = new[] { Task.Run(() => ClaimAsync(nodeA, "node-a"), Ct), Task.Run(() => ClaimAsync(nodeB, "node-b"), Ct), Task.Run(ReadAsync, Ct) };
        await firstRead.Task.WaitAsync(_noDeadlock, Ct);
        for (var chain = 0; chain < chains; chain++)
        {
            var payload = string.Create(CultureInfo.InvariantCulture, $"{{\"Chain\":{chain}}}");
            var steps = await nodeA.CreateChainAsync([.. Enumerable.Range(0, length).Select(_ => Child(payload: payload))], "client", Ct);
            created.Add(steps[0].JobId);
        }

        await stop.CancelAsync();
        await Task.WhenAll(workers).WaitAsync(_noDeadlock, Ct);

        violations.Should().BeEmpty();
        claimed.Should().BeEquivalentTo(created, "each chain's first step is claimed once, by one node, and no later step before it succeeds");
        reads.Should().BePositive();
    }

    [Theory]
    [Trait("Req", "REQ-176")]
    [Trait("Req", "TECH-37")]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task AChainWhoseSessionIsCutBeforeItCommits_StoresNoStep(int blockedStep)
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var steps = Enumerable.Range(0, 3).Select(i => Child(uniqueKey: i == blockedStep ? "held" : null)).ToList();
        int chainPid;
        Task<IReadOnlyList<JobCreation>> chain;
        await using (var holder = await db.OpenAsync())
        {
            // Another session's uncommitted job holds the key, so the chain's insert of that step waits on the unique index.
            await using var holding = await holder.BeginTransactionAsync(Ct);
            await PostgresJobs.InsertActiveHolderAsync(holder, holding, "held");
            chain = Task.Run(() => store.CreateChainAsync(steps, "client", Ct), Ct);
            chainPid = await BlockedBehindAsync(db, holder.ProcessID);
            var written = await db.ScalarAsync<bool>(
                string.Create(CultureInfo.InvariantCulture, $"SELECT backend_xid IS NOT NULL FROM pg_stat_activity WHERE pid = {chainPid}"));
            if (blockedStep > 0)
            {
                written.Should().BeTrue("the steps before the blocked one are written in the chain's transaction");
            }

            await db.TerminateAsync(chainPid);

            await FluentActions.Awaiting(() => chain).Should().ThrowAsync<NpgsqlException>("the chain's session ended before its commit");
            await holding.RollbackAsync(Ct);
        }

        (await db.ScalarAsync<long>("SELECT count(*) FROM bellhop.jobs")).Should().Be(0, "no step of the cut chain is stored");
        (await db.ScalarAsync<long>("SELECT count(*) FROM bellhop.job_transitions")).Should().Be(0);
        var again = await store.CreateChainAsync(steps, "client", Ct);
        again.Select(c => c.Outcome).Should().AllBeEquivalentTo(JobCreationOutcome.Created, "the cut chain left no step and no key behind");
    }

    [Theory]
    [Trait("Req", "REQ-176")]
    [Trait("Req", "REQ-150")]
    [Trait("Req", "TECH-37")]
    [InlineData("Cancelled", 0)]
    [InlineData("Cancelled", 1)]
    [InlineData("Succeeded", 0)]
    [InlineData("Succeeded", 1)]
    public async Task AChainStepWhoseKeysHolderFinishesBeforeTheChainLocksIt_IsCreated_AndTheNextStepContinuesIt(string holderEnds, int keyedStep)
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var holder = (await store.CreateJobAsync(new NewJob("PlainJob", "{}", _parents, uniqueKey: "k"), "client", Ct)).JobId;
        var ended = holderEnds == "Cancelled" ? JobState.Cancelled : JobState.Succeeded;
        var steps = Enumerable.Range(0, 3)
            .Select(i => new NewJob("PlainJob", "{}", _children, uniqueKey: i == keyedStep ? "k" : null, duplicatePolicy: DuplicatePolicy.Ignore))
            .ToList();
        Task<IReadOnlyList<JobCreation>> chain;
        await using (var session = await db.OpenAsync())
        {
            // The chain finds the holder active, then waits on this lock to lock the holder as the next step's parent;
            // meanwhile the holder finishes and gives up its key.
            await using var holding = await session.BeginTransactionAsync(Ct);
            await using (var lockHolder = new NpgsqlCommand($"SELECT id FROM bellhop.jobs WHERE id = {PostgresJobs.Number(holder)} FOR UPDATE", session, holding))
            {
                await lockHolder.ExecuteNonQueryAsync(Ct);
            }

            chain = Task.Run(() => store.CreateChainAsync(steps, "client", Ct), Ct);
            await BlockedBehindAsync(db, session.ProcessID);
            await using (var finish = new NpgsqlCommand($"UPDATE bellhop.jobs SET state = {(int)ended} WHERE id = {PostgresJobs.Number(holder)}", session, holding))
            {
                await finish.ExecuteNonQueryAsync(Ct);
            }

            await holding.CommitAsync(Ct);
        }

        var creations = await chain.WaitAsync(_noDeadlock, Ct);

        creations.Select(c => c.Outcome).Should().AllBeEquivalentTo(JobCreationOutcome.Created, "the key was free once the holder finished, so no step is a duplicate");
        creations.Select(c => c.JobId).Should().NotContain(holder);
        var jobs = new List<JobInfo>();
        foreach (var creation in creations)
        {
            jobs.Add((await store.GetJobAsync(creation.JobId, Ct))!);
            (await store.GetJobHistoryAsync(creation.JobId, Ct))!.Select(t => (t.From, t.To, t.Reason))
                .Should().Equal([(null, creation.State!.Value, JobTransitionReason.Created)], "step {0} was created once, by the chain decided again", creation.JobId);
        }

        jobs.Select(j => (j.State, j.ParentId, j.ContinuationCondition)).Should().Equal(
            (JobState.Enqueued, (JobId?)null, (ContinuationCondition?)null),
            (JobState.Awaiting, (JobId?)jobs[0].Id, (ContinuationCondition?)ContinuationCondition.OnSuccess),
            (JobState.Awaiting, (JobId?)jobs[1].Id, (ContinuationCondition?)ContinuationCondition.OnSuccess));
        jobs[keyedStep].UniqueKey.Should().Be("k");
        (await db.ScalarAsync<long>("SELECT count(*) FROM bellhop.jobs")).Should().Be(4, "the chain's first try was rolled back");
        (await store.GetJobAsync(holder, Ct))!.State.Should().Be(ended);
    }

    [Theory]
    [Trait("Req", "REQ-173")]
    [Trait("Req", "REQ-134")]
    [Trait("Req", "REQ-176")]
    [Trait("Req", "TECH-37")]
    [InlineData(3)]
    [InlineData(5)]
    [InlineData(8)]
    public async Task ACancelOfAChainsRoot_RacingACancelOfAnAwaitingMiddleStepOnAnotherNode_CancelsEachStepOnce_WithoutADeadlock(int length)
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var nodeA = await db.CreateMigratedStoreAsync();
        await using var nodeB = db.CreateStore();
        var (middleByOperator, middleByCascade) = (0, 0);
        for (var round = 0; round < _rounds; round++)
        {
            var steps = (await nodeA.CreateChainAsync([.. Enumerable.Range(0, length).Select(_ => Child())], "client", Ct)).Select(c => c.JobId).ToList();
            var middle = 1 + (round % (length - 2));
            var random = new Random(round);
            var (rootSpin, middleSpin) = (random.Next(_spin), random.Next(_middleCancelSpin));
            using var start = new ManualResetEventSlim();

            var root = Task.Run(
                () =>
                {
                    start.Wait(Ct);
                    Thread.SpinWait(rootSpin);
                    return nodeA.CancelJobAsync(steps[0], "node-a", Ct);
                },
                Ct);
            var operatorCancel = Task.Run(
                () =>
                {
                    start.Wait(Ct);
                    Thread.SpinWait(middleSpin);
                    return nodeB.CancelJobAsync(steps[middle], "node-b", Ct);
                },
                Ct);
            start.Set();
            await Task.WhenAll(root, operatorCancel).WaitAsync(_noDeadlock, Ct);

            (await root)!.Changed.Should().BeTrue($"round {round}");
            for (var i = 1; i < length; i++)
            {
                (await nodeB.GetJobAsync(steps[i], Ct))!.State.Should().Be(JobState.Cancelled, $"round {round}: step {i} of {length}");
                var history = (await nodeB.GetJobHistoryAsync(steps[i], Ct))!;
                history.Where(t => t.To == JobState.Cancelled).Should().ContainSingle($"round {round}: step {i} is cancelled once, by one cascade or the operator")
                    .Which.From.Should().Be(JobState.Awaiting);
                if (i > middle)
                {
                    history[^1].Reason.Should().Be(JobTransitionReason.ParentCancelled, $"round {round}: step {i}");
                }
            }

            _ = (await nodeB.GetJobHistoryAsync(steps[middle], Ct))![^1].Reason == JobTransitionReason.Cancelled ? middleByOperator++ : middleByCascade++;
        }

        TestContext.Current.TestOutputHelper?.WriteLine($"the operator cancelled the middle step in {middleByOperator} rounds, the root's cascade in {middleByCascade}");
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

    /// <summary>Puts a parent in <see cref="_parents"/> where the outcome starts from; the call that brings it about, on node A.</summary>
    private static async Task<(JobId Parent, Func<Task> Finish)> PrepareAsync(TestDatabase db, PostgreSqlJobStore store, string outcome)
    {
        var deadLetters = outcome.StartsWith("DeadLettered", StringComparison.Ordinal);
        var parent = (await store.CreateJobAsync(Parent(deadLetters ? 1 : 5), "client", Ct)).JobId;
        if (outcome == "CancelledByOperator")
        {
            return (parent, () => store.CancelJobAsync(parent, "node-a", Ct));
        }

        var claim = (await store.ClaimJobByIdAsync(parent, "node-a", _lease, Ct)).Claimed!;
        switch (outcome)
        {
            case "Succeeded":
                return (parent, () => store.MarkJobSucceededAsync(parent, claim.LeaseToken, "node-a", null, null, Ct));
            case "DeadLettered":
                return (parent, () => store.MarkJobFailedAsync(
                    parent, claim.LeaseToken, "node-a", _failure, null, JobTransitionReason.AttemptsExhausted, null, Ct));
            case "DeadLetteredByRecovery":
                await db.MoveBackAsync(parent, "lease_expires_at", 120);
                return (parent, () => store.RecoverExpiredLeasesAsync(10, "node-a", Ct));
            default:
                (await store.CancelJobAsync(parent, "operator", Ct))!.Job.CancellationRequested.Should().BeTrue();
                return (parent, () => store.MarkJobCancelledAsync(parent, claim.LeaseToken, "node-a", null, null, Ct));
        }
    }
}
