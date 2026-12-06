using Bellhop.Jobs;
using Bellhop.PostgreSql.Schema;
using Bellhop.PostgreSql.Storage;
using Bellhop.Storage;
using Npgsql;

namespace Bellhop.PostgreSql.Tests.Jobs;

/// <summary>
/// Claims on the PostgreSQL store take the job with FOR UPDATE SKIP LOCKED: workers on separate connections claiming at
/// once each get a different job, a job another session has locked is passed over without waiting for it, and an idle
/// store's claim first asks with one light read whether any job waits, without the claim's transaction.
/// </summary>
public sealed class ClaimLockingStoreTests(PostgresServer server)
{
    private static readonly TimeSpan _lease = TimeSpan.FromMinutes(1);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static JobClaim Claim(string node = "node-a", string queue = "default") => new(node, [queue], ["PlainJob"], _lease);

    [Fact]
    [Trait("Req", "TECH-39")]
    [Trait("Req", "INV-103")]
    public async Task WorkersOnSeparateConnections_ClaimingAtOnceFromAQueueWithFewerJobs_EachJobIsClaimedByExactlyOne()
    {
        await using var db = await server.CreateDatabaseAsync();
        var workers = new List<PostgreSqlJobStore>();
        for (var i = 0; i < 8; i++)
        {
            workers.Add(await db.CreateMigratedStoreAsync());
        }

        try
        {
            for (var round = 0; round < 15; round++)
            {
                var queue = $"round-{round}";
                var jobs = new List<JobId>();
                for (var i = 0; i < 3; i++)
                {
                    jobs.Add((await workers[0].CreateJobAsync(new NewJob("PlainJob", "{}", queue), "client", Ct)).JobId);
                }

                using var barrier = new Barrier(workers.Count);
                var claims = await Task.WhenAll(workers.Select((worker, n) => Task.Run(
                    () => { barrier.SignalAndWait(Ct); return worker.ClaimJobAsync(Claim($"node-{n}", queue), Ct); }, Ct)));

                var claimed = claims.Where(c => c is not null).Select(c => c!.Job.Id).ToList();
                claimed.Should().BeEquivalentTo(jobs, $"round {round}: every job is claimed, and none by two workers");
                claims.Where(c => c is not null).Select(c => c!.LeaseToken).Should().OnlyHaveUniqueItems();
                foreach (var job in jobs)
                {
                    var stored = (await workers[0].GetJobAsync(job, Ct))!;
                    (stored.State, stored.Attempt).Should().Be((JobState.Processing, 1), $"round {round}");
                    (await workers[0].GetJobHistoryAsync(job, Ct))!.Count(t => t.Reason == JobTransitionReason.Claimed).Should().Be(1, $"round {round}");
                }
            }
        }
        finally
        {
            foreach (var worker in workers)
            {
                await worker.DisposeAsync();
            }
        }
    }

    [Fact]
    [Trait("Req", "TECH-39")]
    [Trait("Req", "INV-103")]
    public async Task AJobAnotherSessionHasLocked_IsPassedOverWithoutWaiting_AndIsClaimableOnceTheLockIsReleased()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var following = (await store.CreateJobAsync(new NewJob("PlainJob", "{}", "default"), "client", Ct)).JobId;
        var next = (await store.CreateJobAsync(new NewJob("PlainJob", "{}", "default", priority: 10), "client", Ct)).JobId;
        await using var session = await db.OpenAsync();
        await using var locking = await session.BeginTransactionAsync(Ct);
        await using (var command = new NpgsqlCommand($"SELECT id FROM bellhop.jobs WHERE id = {PostgresJobs.Number(next)} FOR UPDATE", session, locking))
        {
            await command.ExecuteNonQueryAsync(Ct);
        }

        // The claim gets the lock's timeout: a claim that waited for the row would fail it rather than pass.
        await using var impatient = new PostgreSqlJobStore(
            new NpgsqlConnectionStringBuilder(db.ConnectionString) { Options = "-c lock_timeout=2000" }.ConnectionString,
            new PostgreSqlStoreOptions(),
            Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance);
        var passedOver = await impatient.ClaimJobAsync(Claim(), Ct);

        passedOver!.Job.Id.Should().Be(following, "the next job by priority is locked, so the claim takes the one after it");
        (await impatient.ClaimJobAsync(Claim("node-b"), Ct)).Should().BeNull("the only other job is still locked");
        await locking.RollbackAsync(Ct);
        (await impatient.ClaimJobAsync(Claim("node-b"), Ct))!.Job.Id.Should().Be(next, "the lock is gone, so the job is claimable again");
    }

    [Fact]
    [Trait("Req", "TECH-39")]
    public void Inspection_TheClaimStatementsTakeTheJobWithForUpdateSkipLocked()
    {
        var sql = new StoreSql("bellhop");

        sql.ClaimJob.Should().Contain("FOR UPDATE OF j SKIP LOCKED");
        sql.ClaimJobById.Should().Contain("FOR UPDATE OF j SKIP LOCKED");
        sql.PromoteDueJobs.Should().Contain("FOR UPDATE SKIP LOCKED", "a promotion also skips the jobs another node is moving");
    }

    [Fact]
    [Trait("Req", "NFR-10")]
    [Trait("Req", "TECH-39")]
    [Trait("Req", "REQ-103")]
    public async Task AfterAClaimThatFoundNothing_TheNextClaimFirstAsksWhetherAJobWaits_AndClaimsOnlyWhenOneDoes()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        (await store.ClaimJobAsync(Claim(), Ct)).Should().BeNull("the store is empty");
        await using var session = await db.OpenAsync();
        await using var holding = await session.BeginTransactionAsync(Ct);
        await using (var command = new NpgsqlCommand($"SELECT pg_advisory_xact_lock({AdvisoryLockKey.Controls("bellhop")})", session, holding))
        {
            await command.ExecuteNonQueryAsync(Ct);
        }

        // A claim's transaction takes the controls lock shared, so it would wait for the session; the probe does not.
        (await store.ClaimJobAsync(Claim(), Ct).WaitAsync(TimeSpan.FromSeconds(10), Ct)).Should().BeNull("no job waits, so the claim ends at the probe");
        await store.CreateJobAsync(new NewJob("SendWelcomeEmail", "{}", "default"), "client", Ct);
        await store.CreateJobAsync(new NewJob("PlainJob", "{}", "elsewhere"), "client", Ct);
        (await store.ClaimJobAsync(Claim(), Ct).WaitAsync(TimeSpan.FromSeconds(10), Ct)).Should().BeNull("no job of the claim's names waits in its queues");
        var waiting = (await store.CreateJobAsync(new NewJob("PlainJob", "{}", "default"), "client", Ct)).JobId;

        var claim = store.ClaimJobAsync(Claim(), Ct);
        await Polling.UntilAsync(
            async () => await db.ScalarAsync<long>(
                "SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock'") > 0,
            "the claim's transaction waits for the controls lock, since a job waits");
        claim.IsCompleted.Should().BeFalse();
        await holding.CommitAsync(Ct);

        (await claim)!.Job.Id.Should().Be(waiting);
        (await store.ClaimJobAsync(Claim(), Ct)).Should().BeNull("the claim after one that found a job runs the claim itself, and finds none");
    }

    [Fact]
    [Trait("Req", "TECH-39")]
    [Trait("Req", "REQ-123")]
    public async Task AnIdleStoresProbe_FindsAJobInAPausedQueue_ButTheClaimStillRefusesIt()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        (await store.ClaimJobAsync(Claim(), Ct)).Should().BeNull();
        await store.SetQueuePausedAsync("default", true, Ct);
        var job = (await store.CreateJobAsync(new NewJob("PlainJob", "{}", "default"), "client", Ct)).JobId;

        (await store.ClaimJobAsync(Claim(), Ct)).Should().BeNull("the queue is paused");
        (await store.ClaimJobAsync(Claim(), Ct)).Should().BeNull();
        await store.SetQueuePausedAsync("default", false, Ct);

        (await store.ClaimJobAsync(Claim(), Ct))!.Job.Id.Should().Be(job);
    }
}
