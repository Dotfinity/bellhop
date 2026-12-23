using Bellhop.Jobs;
using Bellhop.PostgreSql.Schema;
using Bellhop.PostgreSql.Storage;
using Bellhop.Storage;
using Npgsql;

namespace Bellhop.PostgreSql.Tests.Throttles;

/// <summary>
/// Concurrency keys and LongRunning limits on the PostgreSQL store's claim: a key held by its Max is skipped for the next
/// job, its holders are the processing jobs of every node and queue, a lowered Max stops nobody, and Inline claims by id
/// judge the keys but not the LongRunning limit.
/// </summary>
public sealed class ConcurrencyKeyStoreTests(PostgresServer server)
{
    private const string _key = "tenant:7";

    private static readonly TimeSpan _lease = TimeSpan.FromMinutes(1);

    private static readonly JobFailure _failure = new("System.InvalidOperationException", "it failed", "at Somewhere()");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static TheoryData<string> HolderEndings => new("succeeded", "failed with a retry", "dead-lettered", "released", "cancelled", "lease recovered");

    private static JobClaim Claim(string node = "node-a", int? longRunningLimit = null, params string[] queues) =>
        new(node, queues.Length == 0 ? ["default"] : queues, ["PlainJob"], _lease, longRunningLimit);

    private static NewJob Keyed(string? key = _key, int priority = 0, string queue = "default", bool longRunning = false) =>
        new("PlainJob", "{}", queue, priority, concurrencyKey: key, isLongRunning: longRunning);

    private static async Task<JobId> CreateAsync(PostgreSqlJobStore store, NewJob job) => (await store.CreateJobAsync(job, "client", Ct)).JobId;

    [Fact]
    [Trait("Req", "INV-108")]
    [Trait("Req", "INV-111")]
    [Trait("Req", "REQ-156")]
    [Trait("Req", "TECH-37")]
    public async Task AKeyWithoutAMax_IsAMutex_AndItsNextJobIsSkippedForTheNextInPriorityOrder_UntilTheHolderEnds()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var first = await CreateAsync(store, Keyed(priority: 10));
        var blocked = await CreateAsync(store, Keyed(priority: 5));
        var unkeyed = await CreateAsync(store, Keyed(key: null, priority: 1));
        var otherKey = await CreateAsync(store, Keyed(key: "tenant:8"));

        var holder = (await store.ClaimJobAsync(Claim(), Ct))!;
        holder.Job.Id.Should().Be(first);
        (await store.ClaimJobAsync(Claim("node-b"), Ct))!.Job.Id.Should().Be(unkeyed, "the next job by priority waits for its key, so the one after it is claimed");
        (await store.ClaimJobAsync(Claim("node-b"), Ct))!.Job.Id.Should().Be(otherKey, "a held tenant:7 does not hold back tenant:8");
        (await store.ClaimJobAsync(Claim("node-b"), Ct)).Should().BeNull("the only job left waits for its key");

        var waiting = (await store.GetJobAsync(blocked, Ct))!;
        (waiting.State, waiting.Attempt, waiting.RetryAt, waiting.LeaseOwner).Should().Be((JobState.Enqueued, 0, (DateTimeOffset?)null, (string?)null));
        (await store.GetJobHistoryAsync(blocked, Ct))!.Should().ContainSingle("waiting for a key records no transition");

        (await store.EndRunAsync(first, holder.LeaseToken, "node-a", RunOutcome.Succeeded(), Ct)).Should().NotBeNull();
        var next = (await store.ClaimJobAsync(Claim("node-b"), Ct))!;
        (next.Job.Id, next.Job.Attempt, next.Job.ConcurrencyKey).Should().Be((blocked, 1, _key), "its attempt counts the claim only, not the wait");
    }

    [Fact]
    [Trait("Req", "INV-108")]
    [Trait("Req", "TECH-37")]
    public async Task AKeyWithMaxN_AdmitsNHolders_AcrossNodesAndQueues_AndNoMore()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        await using var other = await db.CreateMigratedStoreAsync();
        (await store.SetConcurrencyKeyMaxAsync(_key, 3, Ct)).Should().BeTrue();
        for (var i = 0; i < 3; i++)
        {
            await CreateAsync(store, Keyed(queue: "first"));
            await CreateAsync(store, Keyed(queue: "second"));
        }

        (await store.ClaimJobAsync(Claim("node-a", queues: "first"), Ct)).Should().NotBeNull();
        (await store.ClaimJobAsync(Claim("node-a", queues: "first"), Ct)).Should().NotBeNull();
        (await other.ClaimJobAsync(Claim("node-b", queues: "second"), Ct)).Should().NotBeNull();

        (await other.ClaimJobAsync(Claim("node-b", queues: "second"), Ct)).Should().BeNull("node-a's holders in another queue count too");
        (await store.ClaimJobAsync(Claim("node-a", queues: "first"), Ct)).Should().BeNull();
        (await db.ScalarAsync<long>($"SELECT count(*) FROM bellhop.jobs WHERE state = {(int)JobState.Processing}")).Should().Be(3);
    }

    [Theory]
    [MemberData(nameof(HolderEndings))]
    [Trait("Req", "INV-108")]
    [Trait("Req", "REQ-156")]
    [Trait("Req", "TECH-37")]
    public async Task AHolderThatLeavesProcessing_FreesItsSlot_ForTheNextJobWithTheKey(string ending)
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var held = await CreateAsync(store, Keyed());
        var holder = (await store.ClaimJobAsync(Claim(), Ct))!;
        holder.Job.Id.Should().Be(held);

        // Ahead of the holder by priority, should the holder's ending enqueue it again.
        var next = await CreateAsync(store, Keyed(priority: 5));
        (await store.ClaimJobAsync(Claim("node-b"), Ct)).Should().BeNull("the key is held");

        switch (ending)
        {
            case "succeeded":
                (await store.EndRunAsync(held, holder.LeaseToken, "node-a", RunOutcome.Succeeded(), Ct)).Should().NotBeNull();
                break;
            case "failed with a retry":
                (await store.EndRunAsync(held, holder.LeaseToken, "node-a", RunOutcome.Failed(_failure, TimeSpan.FromHours(1), JobTransitionReason.Failed), Ct)).Should().NotBeNull();
                break;
            case "dead-lettered":
                (await store.EndRunAsync(held, holder.LeaseToken, "node-a", RunOutcome.Failed(_failure, null, JobTransitionReason.AttemptsExhausted), Ct)).Should().NotBeNull();
                break;
            case "released":
                (await store.EndRunAsync(held, holder.LeaseToken, "node-a", RunOutcome.HandedBack, Ct)).Should().NotBeNull();
                break;
            case "cancelled":
                await store.CancelJobAsync(held, "operator", Ct);
                (await store.EndRunAsync(held, holder.LeaseToken, "node-a", RunOutcome.Cancelled(), Ct)).Should().NotBeNull();
                break;
            default:
                await db.MoveBackAsync(held, "lease_expires_at", 120);
                (await store.ClaimJobAsync(Claim("node-b"), Ct)).Should().BeNull("a job whose lease ran out holds its key until lease recovery moves it");
                (await store.RecoverExpiredLeasesAsync(10, "node-b", Ct)).Select(j => j.Id).Should().Equal(held);
                break;
        }

        (await store.GetJobAsync(held, Ct))!.State.Should().NotBe(JobState.Processing);
        (await store.ClaimJobAsync(Claim("node-b"), Ct))!.Job.Id.Should().Be(next, $"a holder {ending} no longer holds the key");
    }

    [Fact]
    [Trait("Req", "REQ-158")]
    [Trait("Req", "INV-108")]
    [Trait("Req", "TECH-37")]
    public async Task LoweringMaxBelowTheHolders_StopsNoHolder_AndAdmitsNoClaimUntilFewerThanTheNewMaxHold()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        await store.SetConcurrencyKeyMaxAsync(_key, 3, Ct);
        for (var i = 0; i < 6; i++)
        {
            await CreateAsync(store, Keyed());
        }

        var holders = new List<ClaimedJob>();
        for (var i = 0; i < 3; i++)
        {
            holders.Add((await store.ClaimJobAsync(Claim(i % 2 == 0 ? "node-a" : "node-b"), Ct))!);
        }

        (await store.SetConcurrencyKeyMaxAsync(_key, 1, Ct)).Should().BeTrue();

        foreach (var holder in holders)
        {
            var job = (await store.GetJobAsync(holder.Job.Id, Ct))!;
            (job.State, job.LeaseOwner, job.Attempt).Should().Be((JobState.Processing, holder.Job.LeaseOwner, 1), "a lowered Max stops no running job");
            (await store.RenewLeaseAsync(holder.Job.Id, holder.LeaseToken, _lease, Ct)).Should().NotBeNull("the holder keeps its lease");
        }

        for (var ended = 0; ended < 3; ended++)
        {
            (await store.ClaimJobAsync(Claim(), Ct)).Should().BeNull($"{3 - ended} jobs hold the key, at least the new Max of 1");
            var holder = holders[ended];
            (await store.EndRunAsync(holder.Job.Id, holder.LeaseToken, holder.Job.LeaseOwner!, RunOutcome.Succeeded(), Ct)).Should().NotBeNull();
        }

        (await store.ClaimJobAsync(Claim(), Ct)).Should().NotBeNull("none holds the key now");
        (await store.ClaimJobAsync(Claim(), Ct)).Should().BeNull("the new Max is 1");

        (await store.SetConcurrencyKeyMaxAsync(_key, 2, Ct)).Should().BeTrue();
        (await store.ClaimJobAsync(Claim("node-b"), Ct)).Should().NotBeNull("the next claim after the raise is judged by the new Max");
        (await store.ClaimJobAsync(Claim("node-b"), Ct)).Should().BeNull();
    }

    [Fact]
    [Trait("Req", "INV-112")]
    [Trait("Req", "REQ-123")]
    [Trait("Req", "TECH-37")]
    public async Task LongRunningJobs_AreLimitedPerNode_WhileTheNodeStillClaimsOtherJobs()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var longRunning = new List<JobId>();
        for (var i = 0; i < 5; i++)
        {
            longRunning.Add(await CreateAsync(store, Keyed(key: null, priority: 10, longRunning: true)));
        }

        var plain = new[] { await CreateAsync(store, Keyed(key: null)), await CreateAsync(store, Keyed(key: null)) };
        await CreateAsync(store, Keyed(key: null, queue: "elsewhere", longRunning: true));

        var a1 = (await store.ClaimJobAsync(Claim("node-a", 2), Ct))!;
        var a2 = (await store.ClaimJobAsync(Claim("node-a", 2), Ct))!;
        (await store.ClaimJobAsync(Claim("node-a", 2), Ct))!.Job.Id.Should().Be(plain[0], "node-a has two LongRunning jobs, its limit, so it claims the next job that is not");
        (await store.ClaimJobAsync(Claim("node-a", 2, "elsewhere", "default"), Ct))!.Job.Id.Should().Be(plain[1], "the limit holds in every queue");
        (await store.ClaimJobAsync(Claim("node-a", 2), Ct)).Should().BeNull();

        (await store.ClaimJobAsync(Claim("node-b", 2), Ct))!.Job.Id.Should().Be(longRunning[2], "each node is judged on its own");
        (await store.ClaimJobAsync(Claim("node-b", 2), Ct))!.Job.Id.Should().Be(longRunning[3]);
        (await store.ClaimJobAsync(Claim("node-b", 2), Ct)).Should().BeNull();

        (await store.EndRunAsync(a1.Job.Id, a1.LeaseToken, "node-a", RunOutcome.Succeeded(), Ct)).Should().NotBeNull();
        (await store.ClaimJobAsync(Claim("node-a", 2), Ct))!.Job.Id.Should().Be(longRunning[4], "a LongRunning slot of node-a is free again");
        (await db.ScalarAsync<long>(
            $"SELECT count(*) FROM bellhop.jobs WHERE state = {(int)JobState.Processing} AND long_running AND lease_owner = 'node-a'")).Should().Be(2);
        new[] { a1.Job.Id, a2.Job.Id }.Should().Equal(longRunning[0], longRunning[1]);
    }

    [Fact]
    [Trait("Req", "INV-112")]
    [Trait("Req", "TECH-37")]
    public async Task WithoutALongRunningLimit_LongRunningJobsAreClaimedLikeAnyOther()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        for (var i = 0; i < 4; i++)
        {
            await CreateAsync(store, Keyed(key: null, longRunning: true));
        }

        for (var i = 0; i < 4; i++)
        {
            (await store.ClaimJobAsync(Claim("node-a"), Ct))!.Job.IsLongRunning.Should().BeTrue();
        }
    }

    [Fact]
    [Trait("Req", "INV-108")]
    [Trait("Req", "INV-109")]
    [Trait("Req", "INV-112")]
    [Trait("Req", "TECH-37")]
    [Trait("Req", "INV-134")]
    public async Task ClaimJobById_IsHeldBackByTheKeyThenTheRate_NotByTheLongRunningLimit_AndRecordsAStart()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        await store.SetRateLimitAsync("api", new Throttling.RateLimit(1, TimeSpan.FromDays(30), Throttling.RateLimitWindow.Fixed), Ct);
        var holder = (await store.ClaimJobByIdAsync(await CreateAsync(store, Keyed()), "node-a", _lease, Ct)).Claimed!;
        var inline = await CreateAsync(store, new NewJob("PlainJob", "{}", "default", concurrencyKey: _key, rateLimitKey: "api", isLongRunning: true));
        var rated = await CreateAsync(store, new NewJob("PlainJob", "{}", "default", rateLimitKey: "api"));

        (await store.ClaimJobByIdAsync(rated, "node-b", _lease, Ct)).Claimed!.Job.Id.Should().Be(rated, "the first start of api");
        (await db.ScalarAsync<long>("SELECT count(*) FROM bellhop.throttle_starts")).Should().Be(1, "a claim by id records a start");
        (await store.ClaimJobByIdAsync(inline, "node-a", _lease, Ct)).Outcome.Should().Be(
            JobClaimByIdOutcome.ConcurrencyKeyHeld, "its key and its rate both hold it back, and the key is judged first");
        (await store.EndRunAsync(holder.Job.Id, holder.LeaseToken, "node-a", RunOutcome.Succeeded(), Ct)).Should().NotBeNull();
        (await store.ClaimJobByIdAsync(inline, "node-a", _lease, Ct)).Outcome.Should().Be(
            JobClaimByIdOutcome.RateLimitReached, "the claim by id took api's one start in the window");
        (await store.GetJobAsync(inline, Ct))!.State.Should().Be(JobState.Enqueued, "a refused job is left as it is");
        (await db.ScalarAsync<long>("SELECT count(*) FROM bellhop.throttle_starts")).Should().Be(1, "a refusal records no start");

        var longRunning = await CreateAsync(store, Keyed(key: null, longRunning: true));
        var other = await CreateAsync(store, Keyed(key: null, longRunning: true));
        (await store.ClaimJobAsync(Claim("node-a", 1), Ct))!.Job.Id.Should().Be(longRunning, "api's rate holds back the job before it");
        (await store.ClaimJobAsync(Claim("node-a", 1), Ct)).Should().BeNull("node-a's one LongRunning slot is taken");
        (await store.ClaimJobByIdAsync(other, "node-a", _lease, Ct)).Claimed!.Job.Id.Should().Be(
            other, "the LongRunning limit is a worker's, and a claim by id is no worker's");
    }

    [Fact]
    [Trait("Req", "SCN-106")]
    [Trait("Req", "INV-108")]
    [Trait("Req", "REQ-123")]
    [Trait("Req", "TECH-37")]
    public async Task Scn106_TheSecondJobOfAMutexKey_IsNotClaimedByAFreeWorkerOfAnotherNode_WhileTheFirstIsProcessing()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var nodeA = await db.CreateMigratedStoreAsync();
        await using var nodeB = db.CreateStore();
        await nodeA.SetConcurrencyKeyMaxAsync(_key, 1, Ct);
        var j1 = await CreateAsync(nodeA, Keyed(priority: 1));
        var j2 = await CreateAsync(nodeA, Keyed());

        var claimed = (await nodeA.ClaimJobAsync(Claim("node-a"), Ct))!;
        claimed.Job.Id.Should().Be(j1);

        (await nodeB.ClaimJobAsync(Claim("node-b"), Ct)).Should().BeNull("j1 is processing, so j2's claim is impossible");
        (await nodeA.ClaimJobAsync(Claim("node-a"), Ct)).Should().BeNull("nor can the node that holds j1 claim j2");
        var waiting = (await nodeA.GetJobAsync(j2, Ct))!;
        (waiting.State, waiting.Attempt).Should().Be((JobState.Enqueued, 0));
    }

    [Fact]
    [Trait("Req", "INV-108")]
    [Trait("Req", "TECH-51")]
    [Trait("Req", "TECH-37")]
    public async Task AClaimWithAJobWithAKeyInItsQueues_WaitsForTheLimitsLock_AndOneWithoutDoesNot()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        await CreateAsync(store, Keyed(key: null, queue: "plain"));
        var keyed = await CreateAsync(store, Keyed());
        await using var session = await db.OpenAsync();
        await using var holding = await session.BeginTransactionAsync(Ct);
        await using (var command = new NpgsqlCommand($"SELECT pg_advisory_xact_lock({AdvisoryLockKey.ConcurrencyLimits("bellhop")})", session, holding))
        {
            await command.ExecuteNonQueryAsync(Ct);
        }

        (await store.ClaimJobAsync(Claim(queues: "plain"), Ct).WaitAsync(TimeSpan.FromSeconds(10), Ct))
            .Should().NotBeNull("a claim with no job with a key in its queues takes no limits lock");

        var claim = store.ClaimJobAsync(Claim(), Ct);
        await Polling.UntilAsync(
            async () => await db.ScalarAsync<long>(
                "SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock'") > 0,
            "the claim waits for the limits lock, since a job with a key waits in its queue");
        claim.IsCompleted.Should().BeFalse();
        await holding.CommitAsync(Ct);

        (await claim)!.Job.Id.Should().Be(keyed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Req", "INV-108")]
    [Trait("Req", "INV-109")]
    [Trait("Req", "TECH-51")]
    [Trait("Req", "TECH-37")]
    public async Task AJobWithAKeyEnqueuedAfterTheClaimFoundNoneToLockFor_IsNotClaimedByThatClaim(bool keysWaitedAtTheStoresLastClaim)
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        if (keysWaitedAtTheStoresLastClaim)
        {
            // A claim that finds a job with a key waiting makes the store send its next claim whole, with the throttles.
            await CreateAsync(store, Keyed());
            var blocked = await CreateAsync(store, Keyed());
            await CreateAsync(store, Keyed(key: null));
            (await store.ClaimJobAsync(Claim(), Ct))!.Job.ConcurrencyKey.Should().Be(_key);
            (await store.ClaimJobAsync(Claim(), Ct))!.Job.ConcurrencyKey.Should().BeNull("the other job with the key waits for it");
            (await store.CancelJobAsync(blocked, "operator", Ct))!.Changed.Should().BeTrue();
        }
        else
        {
            await CreateAsync(store, Keyed(key: null));
            (await store.ClaimJobAsync(Claim(), Ct)).Should().NotBeNull("the store's first claim, so the next one claims without a probe");
        }

        var later = await CreateAsync(store, Keyed(key: null));

        // The claim statement reads the store's state, which the lock statement before it does not: holding that table
        // stops the claim between the two, after it decided not to take the limits lock.
        await using var session = await db.OpenAsync();
        await using var holding = await session.BeginTransactionAsync(Ct);
        await using (var command = new NpgsqlCommand("LOCK TABLE bellhop.store_state IN ACCESS EXCLUSIVE MODE", session, holding))
        {
            await command.ExecuteNonQueryAsync(Ct);
        }

        var claim = store.ClaimJobAsync(Claim(), Ct);
        await Polling.UntilAsync(
            async () => await db.ScalarAsync<long>(
                "SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock'") > 0,
            "the claim statement waits for the store's state");
        await using (var insert = new NpgsqlCommand(
            $"""
            INSERT INTO bellhop.jobs (name, queue, priority, state, payload, created_at, enqueued_at, enqueue_order, max_attempts, retry_delay_ticks, timeout_ticks, concurrency_key, rate_limit_key)
            VALUES ('PlainJob', 'default', 100, {(int)JobState.Enqueued}, '{"{}"}', now(), now(), nextval('bellhop.enqueue_order'), 5, ARRAY[]::bigint[], 0, 'tenant:9', 'api')
            """,
            session,
            holding))
        {
            await insert.ExecuteNonQueryAsync(Ct);
        }

        await holding.CommitAsync(Ct);

        (await claim)!.Job.Id.Should().Be(later, "a claim that did not take the limits lock never claims a job with a key, though it now sees one first by priority");
        (await store.ClaimJobAsync(Claim(), Ct))!.Job.ConcurrencyKey.Should().Be("tenant:9", "the next claim takes the lock and the job");
    }

    [Fact]
    [Trait("Req", "INV-111")]
    [Trait("Req", "INV-108")]
    [Trait("Req", "TECH-37")]
    public async Task AStoreThatClaimedOnlyJobsWithoutKeys_ClaimsAJobWithAKeyEnqueuedAheadOfThemNext_AndKeepsTheOrderAfterwards()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var plain = new List<JobId>();
        for (var i = 0; i < 4; i++)
        {
            plain.Add(await CreateAsync(store, Keyed(key: null)));
        }

        (await store.ClaimJobAsync(Claim(), Ct))!.Job.Id.Should().Be(plain[0]);
        (await store.ClaimJobAsync(Claim(), Ct))!.Job.Id.Should().Be(plain[1], "no job with a key has waited yet");
        var first = await CreateAsync(store, Keyed(priority: 5));
        var second = await CreateAsync(store, Keyed(priority: 5));
        var rateKeyed = await CreateAsync(store, new NewJob("PlainJob", "{}", "default", 3, rateLimitKey: "api"));

        var holder = (await store.ClaimJobAsync(Claim(), Ct))!;
        holder.Job.Id.Should().Be(first, "a job with a key ahead by priority is claimed first, however the store claimed before");
        (await store.ClaimJobAsync(Claim(), Ct))!.Job.Id.Should().Be(rateKeyed, "the second waits for the key, so the next by priority is claimed");
        (await store.ClaimJobAsync(Claim(), Ct))!.Job.Id.Should().Be(plain[2]);
        (await store.EndRunAsync(first, holder.LeaseToken, "node-a", RunOutcome.Succeeded(), Ct)).Should().NotBeNull();
        (await store.ClaimJobAsync(Claim(), Ct))!.Job.Id.Should().Be(second, "the key is free again and its job is ahead by priority");
        (await store.ClaimJobAsync(Claim(), Ct))!.Job.Id.Should().Be(plain[3]);
        (await store.ClaimJobAsync(Claim(), Ct)).Should().BeNull();
    }

    [Fact]
    [Trait("Req", "TECH-51")]
    [Trait("Req", "TECH-37")]
    public void Inspection_TheThrottleChecksArePartOfTheClaimStatement_AndNoLockLibraryIsReferenced()
    {
        var sql = new StoreSql("bellhop");

        sql.ClaimJob.Should().Contain("full_keys").And.Contain("exhausted_keys").And.Contain("long_running").And.Contain("throttle_starts");
        sql.ClaimUnthrottledJob.Should().Contain("j.concurrency_key IS NULL AND j.rate_limit_key IS NULL", "the claim without the throttle sets never takes a job with a key");
        sql.TakeConcurrencyLimitsIfLimited.Should().Contain("pg_advisory_xact_lock(@limits_key)").And.Contain("concurrency_key IS NOT NULL OR rate_limit_key IS NOT NULL");
        typeof(PostgreSqlJobStore).Assembly.GetReferencedAssemblies().Select(a => a.Name!)
            .Should().OnlyContain(n => n == "Npgsql" || n == "Bellhop" || n.StartsWith("System", StringComparison.Ordinal) || n.StartsWith("Microsoft.", StringComparison.Ordinal));
        typeof(IJobStore).Assembly.GetReferencedAssemblies().Select(a => a.Name!)
            .Should().OnlyContain(n => n.StartsWith("System", StringComparison.Ordinal) || n.StartsWith("Microsoft.", StringComparison.Ordinal) || n == "netstandard");
    }
}
