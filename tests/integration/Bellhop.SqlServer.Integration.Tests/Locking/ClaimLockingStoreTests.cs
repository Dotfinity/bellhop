using System.Data;
using System.Globalization;
using Bellhop.Jobs;
using Bellhop.SqlServer.Storage;
using Bellhop.Storage;
using Microsoft.Data.SqlClient;

namespace Bellhop.SqlServer.Tests.Locking;

/// <summary>
/// Claims on the SQL Server store pick the job with UPDLOCK and READPAST: a job another transaction holds is passed over
/// without waiting for it, workers on separate stores claiming at once each get a different job, and many workers
/// claiming one queue together claim every job once. Each runs with READ_COMMITTED_SNAPSHOT off, SQL Server's default,
/// and on, Azure SQL Database's.
/// </summary>
public sealed class ClaimLockingStoreTests(SqlServerServer server)
{
    private static readonly TimeSpan _lease = TimeSpan.FromMinutes(5);

    // A claim that waited for the locked row would wait as long as the test holds it; this is far longer than a claim
    // takes on an idle server, and far shorter than the test would hold the row.
    private static readonly TimeSpan _noWait = TimeSpan.FromSeconds(5);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static TheoryData<bool, string> LocksAndSnapshots => new()
    {
        { false, "UPDLOCK" },
        { false, "XLOCK" },
        { true, "UPDLOCK" },
        { true, "XLOCK" },
    };

    private static JobClaim Claim(string node = "node-a", string queue = "default") => new(node, [queue], ["PlainJob"], _lease);

    [Theory]
    [MemberData(nameof(LocksAndSnapshots))]
    [Trait("Req", "TECH-41")]
    [Trait("Req", "INV-103")]
    public async Task AJobAnotherTransactionHoldsLocked_IsPassedOverWithoutWaiting_AndIsClaimableOnceTheTransactionEnds(bool readCommittedSnapshot, string hint)
    {
        await using var db = await server.CreateDatabaseAsync(readCommittedSnapshot);
        await using var store = await db.CreateMigratedStoreAsync();
        var following = (await store.CreateJobAsync(new NewJob("PlainJob", "{}", "default"), "client", Ct)).JobId;
        var next = (await store.CreateJobAsync(new NewJob("PlainJob", "{}", "default", priority: 10), "client", Ct)).JobId;
        await using var session = await db.OpenAsync();
        await using var locking = (SqlTransaction)await session.BeginTransactionAsync(Ct);
        await using (var command = new SqlCommand($"SELECT id FROM bellhop.jobs WITH ({hint}, ROWLOCK) WHERE id = @id", session, locking))
        {
            command.Parameters.Add(new SqlParameter("@id", SqlDbType.BigInt) { Value = Number(next) });
            (await command.ExecuteScalarAsync(Ct)).Should().Be(Number(next));
        }

        await using var worker = db.CreateStore(applicationName: "worker");
        var passedOver = await worker.ClaimJobAsync(Claim(), Ct).WaitAsync(_noWait, Ct);

        passedOver!.Job.Id.Should().Be(following, "the next job by priority is locked, so the claim takes the one after it without waiting");
        (await worker.ClaimJobAsync(Claim("node-b"), Ct).WaitAsync(_noWait, Ct)).Should().BeNull("the only other job is still locked");
        await locking.RollbackAsync(Ct);
        (await worker.ClaimJobAsync(Claim("node-b"), Ct).WaitAsync(_noWait, Ct))!.Job.Id.Should().Be(next, "the lock is gone, so the job is claimable again");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Req", "TECH-41")]
    [Trait("Req", "INV-103")]
    public async Task AJobAnotherClaimHoldsInItsOpenTransaction_IsPassedOver_AndNeverClaimedTwice(bool readCommittedSnapshot)
    {
        await using var db = await server.CreateDatabaseAsync(readCommittedSnapshot);
        await using var store = await db.CreateMigratedStoreAsync();
        var held = (await store.CreateJobAsync(new NewJob("PlainJob", "{}", "default", priority: 10), "client", Ct)).JobId;
        var other = (await store.CreateJobAsync(new NewJob("PlainJob", "{}", "default"), "client", Ct)).JobId;
        await using var session = await db.OpenAsync();
        await using var claiming = (SqlTransaction)await session.BeginTransactionAsync(Ct);

        // The store's own claim statement, run in a transaction the test keeps open, as a claim whose commit has not
        // happened yet.
        await using (var command = new SqlCommand(new StoreSql("bellhop").ClaimJob, session, claiming))
        {
            command.Parameters.Add(new SqlParameter("@namespace", SqlDbType.NVarChar, 32) { Value = StoreNamespace.Default });
            command.Parameters.Add(new SqlParameter("@queues", SqlDbType.NVarChar, -1) { Value = "[\"default\"]" });
            command.Parameters.Add(new SqlParameter("@names", SqlDbType.NVarChar, -1) { Value = "[\"PlainJob\"]" });
            command.Parameters.Add(new SqlParameter("@node", SqlDbType.NVarChar, 200) { Value = "node-open" });
            command.Parameters.Add(new SqlParameter("@lease", SqlDbType.BigInt) { Value = _lease.Ticks });
            command.Parameters.Add(new SqlParameter("@long_running_limit", SqlDbType.Int) { Value = DBNull.Value });
            await using var reader = await command.ExecuteReaderAsync(Ct);
            (await reader.ReadAsync(Ct)).Should().BeTrue();
            Convert.ToInt64(reader.GetValue(1), CultureInfo.InvariantCulture).Should().Be(Number(held), "the open claim took the first job by priority");
        }

        await using var worker = db.CreateStore(applicationName: "worker");
        var claimed = await worker.ClaimJobAsync(Claim(), Ct).WaitAsync(_noWait, Ct);

        claimed!.Job.Id.Should().Be(other, "the second worker gets the next eligible job without waiting for the open claim");
        (await worker.ClaimJobAsync(Claim("node-b"), Ct).WaitAsync(_noWait, Ct)).Should().BeNull("no other job is eligible");
        await claiming.CommitAsync(Ct);
        (await worker.ClaimJobAsync(Claim("node-b"), Ct).WaitAsync(_noWait, Ct)).Should().BeNull("the open claim's job is processing once it commits");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Req", "TECH-41")]
    [Trait("Req", "INV-103")]
    public async Task WorkersOnSeparateStores_ClaimingAtOnceFromAQueueWithFewerJobs_EachJobIsClaimedByExactlyOne(bool readCommittedSnapshot)
    {
        await using var db = await server.CreateDatabaseAsync(readCommittedSnapshot);
        await using var seeder = await db.CreateMigratedStoreAsync();
        var workers = Enumerable.Range(0, 8).Select(i => db.CreateStore(applicationName: $"worker-{i}")).ToList();
        try
        {
            for (var round = 0; round < 10; round++)
            {
                var queue = $"round-{round}";
                var jobs = new List<JobId>();
                for (var i = 0; i < 3; i++)
                {
                    jobs.Add((await seeder.CreateJobAsync(new NewJob("PlainJob", "{}", queue), "client", Ct)).JobId);
                }

                using var barrier = new Barrier(workers.Count);
                var claims = await Task.WhenAll(workers.Select((worker, n) => Task.Run(
                    () => { barrier.SignalAndWait(Ct); return worker.ClaimJobAsync(Claim($"node-{n}", queue), Ct); }, Ct)));

                var claimed = claims.Where(c => c is not null).Select(c => c!.Job.Id).ToList();
                claimed.Should().BeEquivalentTo(jobs, $"round {round}: every job is claimed, and none by two workers");
                claims.Where(c => c is not null).Select(c => c!.LeaseToken).Should().OnlyHaveUniqueItems();
                foreach (var job in jobs)
                {
                    var stored = (await seeder.GetJobAsync(job, Ct))!;
                    (stored.State, stored.Attempt).Should().Be((JobState.Processing, 1), $"round {round}");
                    (await seeder.GetJobHistoryAsync(job, Ct))!.Count(t => t.Reason == JobTransitionReason.Claimed).Should().Be(1, $"round {round}");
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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Req", "TECH-41")]
    [Trait("Req", "INV-103")]
    public async Task ManyWorkersOnSeveralStores_ClaimingOneQueueUntilItIsEmpty_ClaimEveryJobOnce_AndNoneIsHeldByTwo(bool readCommittedSnapshot)
    {
        const int JobsCount = 400;
        const int StoresCount = 4;
        const int WorkersPerStoreCount = 3;
        await using var db = await server.CreateDatabaseAsync(readCommittedSnapshot);
        await using (var seeder = await db.CreateMigratedStoreAsync())
        {
            await seeder.CreateJobsAsync(
                [.. Enumerable.Range(0, JobsCount).Select(i => new NewJob("PlainJob", "{}", "default", priority: i % 3))], "client", Ct);
        }

        var stores = Enumerable.Range(0, StoresCount).Select(i => db.CreateStore(applicationName: $"node-{i}")).ToList();
        try
        {
            var claims = await Task.WhenAll(
                Enumerable.Range(0, StoresCount * WorkersPerStoreCount).Select(w => Task.Run(
                    async () =>
                    {
                        var node = $"node-{w % StoresCount}";
                        var store = stores[w % StoresCount];
                        var mine = new List<ClaimedJob>();
                        while (await store.ClaimJobAsync(new JobClaim(node, ["default"], ["PlainJob"], _lease), Ct) is { } claimed)
                        {
                            mine.Add(claimed);

                            // Every other job is finished while the others claim, so claims run beside writes of claimed rows.
                            if (mine.Count % 2 == 0)
                            {
                                (await store.EndRunAsync(claimed.Job.Id, claimed.LeaseToken, node, RunOutcome.Succeeded(), Ct)).Should().NotBeNull();
                            }
                        }

                        return mine;
                    },
                    Ct)));

            var all = claims.SelectMany(c => c).ToList();
            all.Select(c => c.Job.Id).Should().OnlyHaveUniqueItems("no job is held by two workers").And.HaveCount(JobsCount, "every eligible job is claimed");
            all.Select(c => c.LeaseToken).Should().OnlyHaveUniqueItems();
            (await db.ScalarAsync<int>($"SELECT COUNT(*) FROM bellhop.jobs WHERE state = {(int)JobState.Enqueued}")).Should().Be(0);
            (await db.ScalarAsync<int>(
                    $"SELECT COUNT(*) FROM (SELECT job_id FROM bellhop.job_transitions WHERE reason = {(int)JobTransitionReason.Claimed} GROUP BY job_id HAVING COUNT(*) > 1) AS twice"))
                .Should().Be(0, "each job was claimed once");
            claims.Should().OnlyContain(c => c.Count > 0, "every worker took part");
        }
        finally
        {
            foreach (var store in stores)
            {
                await store.DisposeAsync();
            }
        }
    }

    [Fact]
    [Trait("Req", "TECH-41")]
    public void Inspection_TheClaimStatementsPickTheJobWithUpdlockAndReadpast_AndRecordTheClaimInTheSameBatch()
    {
        var sql = new StoreSql("bellhop");

        foreach (var claim in new[] { sql.ClaimJob, sql.ClaimJobById })
        {
            var pick = claim.IndexOf("FROM [bellhop].jobs AS j WITH (UPDLOCK, READPAST, ROWLOCK)", StringComparison.Ordinal);
            pick.Should().BeGreaterThan(0, "the pick reads the jobs table with both hints");
            claim.IndexOf("UPDATE [bellhop].jobs", pick, StringComparison.Ordinal).Should().BeGreaterThan(pick, "the write that records the claim follows in the same batch");
        }

        sql.PromoteDueJobs.Should().Contain("WITH (UPDLOCK, READPAST, ROWLOCK, INDEX(jobs_scheduled))", "a promotion also skips the jobs another node is moving")
            .And.Contain("WITH (UPDLOCK, READPAST, ROWLOCK, INDEX(jobs_failed))", "retries too");
    }

    private static long Number(JobId id) => long.Parse(id.Value, CultureInfo.InvariantCulture);
}
