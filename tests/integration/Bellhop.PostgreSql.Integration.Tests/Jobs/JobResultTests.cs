using System.Collections.Concurrent;
using Bellhop.Jobs;
using Bellhop.PostgreSql.Schema;
using Bellhop.PostgreSql.Storage;
using Bellhop.Storage;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace Bellhop.PostgreSql.Tests.Jobs;

/// <summary>
/// Job results on PostgreSQL: the store reports result storage, migration 8 adds the result columns to a version 7
/// database without touching its jobs, only the result read reads them, and a result written by one node is read on
/// another from the moment the job reads as succeeded.
/// </summary>
public sealed class JobResultTests(PostgresServer server)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "TECH-33")]
    [Trait("Req", "REQ-128")]
    public async Task TheStore_ReportsTransactionalEnqueuePushNotificationsAndResultStorage()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();

        (await store.GetCapabilitiesAsync(Ct)).Should().Be(
            StoreCapabilities.TransactionalEnqueue | StoreCapabilities.PushNotifications | StoreCapabilities.ResultStorage |
            StoreCapabilities.Namespaces);
    }

    [Fact]
    [Trait("Req", "REQ-128")]
    [Trait("Req", "TECH-46")]
    [Trait("Req", "TECH-31")]
    public async Task ADatabaseAtVersionSeven_MigratesToVersionEight_WithNullableResultColumns_ItsJobsHaveNoResult_AndMigratingAgainChangesNothing()
    {
        await using var db = await server.CreateDatabaseAsync();
        foreach (var migration in EmbeddedMigrations.All.Where(m => m.Version <= 7))
        {
            await db.ExecuteAsync($"BEGIN;\n{migration.Render("bellhop")}\nCOMMIT;");
        }

        var old = await db.ScalarAsync<long>(
            FormattableString.Invariant(
                $"""
                INSERT INTO bellhop.jobs (name, queue, priority, state, payload, created_at, enqueued_at, enqueue_order, max_attempts, retry_delay_ticks, timeout_ticks)
                VALUES ('PlainJob', 'default', 0, {(int)JobState.Succeeded}, '{"{}"}', now(), now(), nextval('bellhop.enqueue_order'), 5, ARRAY[]::bigint[], 0)
                RETURNING id
                """));
        await using var store = db.CreateStore();

        (await store.MigrateAsync(Ct)).Select(m => m.Version).Should().Equal(8, 9, 10, 11, 12, 13, 14, 15, 16, 17, 18, 19, 20);

        (await store.GetSchemaAsync(Ct)).StoredVersion.Should().Be(EmbeddedMigrations.ExpectedVersion);
        var columns = await db.ColumnTypesAsync();
        (columns["jobs.result"], columns["jobs.result_size"]).Should().Be(("text", "bigint"));
        (await db.ScalarAsync<long>("SELECT count(*) FROM information_schema.columns WHERE table_schema = 'bellhop' AND table_name = 'jobs' AND column_name IN ('result', 'result_size') AND is_nullable = 'YES'"))
            .Should().Be(2, "both are nullable, so the rows of the release before need no value");
        var oldId = new JobId(old.ToString("D19", System.Globalization.CultureInfo.InvariantCulture));
        (await store.GetJobAsync(oldId, Ct))!.State.Should().Be(JobState.Succeeded, "the job reads as it was");
        (await store.GetJobResultAsync(oldId, Ct)).Should().BeNull("a job of the release before has no stored result");

        var before = await db.SnapshotAsync();
        (await store.MigrateAsync(Ct)).Should().BeEmpty();
        await db.ExecuteAsync($"BEGIN;\n{EmbeddedMigrations.All[7].Render("bellhop")}\nCOMMIT;");
        SchemaSnapshot.Diff(await db.SnapshotAsync(), before).Should().BeEmpty("migration 8 applied again leaves the schema unchanged");

        var created = (await store.CreateJobAsync(new NewJob("PlainJob", "{}", "default"), "client", Ct)).JobId;
        var claim = (await store.ClaimJobByIdAsync(created, "runner", TimeSpan.FromMinutes(1), Ct)).Claimed!;
        (await store.EndRunAsync(created, claim.LeaseToken, "runner", RunOutcome.Succeeded(result: StoredResult.Of("42")), Ct)).Should().NotBeNull();
        (await store.GetJobResultAsync(created, Ct)).Should().Be(StoredResult.Of("42"), "the migrated schema keeps results");
    }

    [Fact]
    [Trait("Req", "REQ-128")]
    [Trait("Req", "TECH-37")]
    public async Task OnlyTheResultRead_ReadsTheResultColumns_SoGetClaimAndListNeverLoadAResult()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using (var migrating = await db.CreateMigratedStoreAsync())
        {
            await migrating.GetSchemaAsync(Ct);
        }

        var role = $"noresult_{Guid.NewGuid():N}"[..24];
        await db.ExecuteAsync(
            $"""
            CREATE ROLE {role} LOGIN PASSWORD '{SecretScan.CanaryPassword}';
            GRANT CONNECT ON DATABASE {db.Name} TO {role};
            GRANT USAGE ON SCHEMA bellhop TO {role};
            GRANT SELECT, INSERT, UPDATE, DELETE ON ALL TABLES IN SCHEMA bellhop TO {role};
            GRANT USAGE, SELECT, UPDATE ON ALL SEQUENCES IN SCHEMA bellhop TO {role};
            REVOKE SELECT ON bellhop.jobs FROM {role};
            DO $$
            BEGIN
                EXECUTE (
                    SELECT format('GRANT SELECT (%s) ON bellhop.jobs TO {role}', string_agg(quote_ident(column_name), ', '))
                    FROM information_schema.columns
                    WHERE table_schema = 'bellhop' AND table_name = 'jobs' AND column_name NOT IN ('result', 'result_size'));
            END
            $$;
            """);
        try
        {
            await using var withheld = new PostgreSqlJobStore(
                StatementStatistics.ConnectionStringOf(db, role), new PostgreSqlStoreOptions(), NullLoggerFactory.Instance);
            var id = (await withheld.CreateJobAsync(new NewJob("PlainJob", "{}", "default"), "client", Ct)).JobId;

            var claim = await withheld.ClaimJobAsync(new JobClaim("runner", ["default"], ["PlainJob"], TimeSpan.FromMinutes(1)), Ct);
            (await withheld.EndRunAsync(id, claim!.LeaseToken, "runner", RunOutcome.Succeeded(result: StoredResult.Of("42")), Ct)).Should().NotBeNull();
            (await withheld.GetJobAsync(id, Ct))!.State.Should().Be(JobState.Succeeded);
            (await withheld.QueryJobsAsync(new JobQuery(), new JobIndexPage(10), Ct)).Select(j => j.Id).Should().Equal(id);
            (await withheld.RequeueJobAsync(id, "operator", JobState.Succeeded, Ct)).Should().NotBeNull("a requeue clears the result without reading it");

            (await FluentActions.Awaiting(() => withheld.GetJobResultAsync(id, Ct)).Should().ThrowAsync<PostgresException>())
                .Which.SqlState.Should().Be(PostgresErrorCodes.InsufficientPrivilege, "the login may not read results, which only GetJobResultAsync reads");
        }
        finally
        {
            await StatementStatistics.DropRoleAsync(db, role);
        }
    }

    [Fact]
    [Trait("Req", "REQ-128")]
    [Trait("Req", "REQ-184")]
    [Trait("Req", "REQ-127")]
    public async Task AResultWrittenOnOneNode_IsReadOnTheOther_FromTheMomentTheJobReadsAsSucceeded()
    {
        await using var db = await server.CreateDatabaseAsync();
        var now = await db.NowAsync();
        await using var workerStore = await db.CreateMigratedStoreAsync();
        await using var readerStore = await db.CreateMigratedStoreAsync();
        await using var worker = await JobNode.StartAsync(
            workerStore, worker: true, clock: now, configure: b => b.AddResultJobs().Configure(o => o.ResultSizeLimit = 50));
        await using var reader = await JobNode.StartAsync(readerStore, clock: now, configure: b => b.AddResultJobs());
        const int Count = 20;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);

        // A reader of the table: no row may read as succeeded while its result is still missing.
        var unstored = new ConcurrentQueue<long>();
        var table = Task.Run(
            async () =>
            {
                await using var connection = await db.OpenAsync();
                while (!stop.IsCancellationRequested)
                {
                    await using var command = new NpgsqlCommand(
                        FormattableString.Invariant($"SELECT id FROM bellhop.jobs WHERE state = {(int)JobState.Succeeded} AND result IS NULL AND result_size IS NULL"),
                        connection);
                    await using var rows = await command.ExecuteReaderAsync(CancellationToken.None);
                    while (await rows.ReadAsync(CancellationToken.None))
                    {
                        unstored.Enqueue(rows.GetInt64(0));
                    }
                }
            },
            CancellationToken.None);
        var pacing = Task.Run(
            async () =>
            {
                while (!stop.IsCancellationRequested)
                {
                    worker.Clock.Advance(worker.PollInterval);
                    await Task.Delay(5, CancellationToken.None);
                }
            },
            CancellationToken.None);

        var ids = new List<JobId>();
        for (var i = 0; i < Count; i++)
        {
            ids.Add((await reader.Client.EnqueueAsync(new PointResultJob(i, -i), ct: Ct)).JobId);
        }

        var oversized = (await reader.Client.EnqueueAsync(new TextResultJob(60), ct: Ct)).JobId;
        var read = new ConcurrentDictionary<JobId, ResultPoint?>();
        await Task.WhenAll(ids.Select(id => Task.Run(
            async () =>
            {
                // The reader asks for the result at the first read that shows the job succeeded.
                await Polling.UntilAsync(async () => (await reader.Client.GetAsync(id, Ct))!.State == JobState.Succeeded, $"job {id} succeeded");
                read[id] = await reader.Client.GetResultAsync<ResultPoint>(id, Ct);
            },
            Ct)));
        await Polling.UntilAsync(async () => (await reader.Client.GetAsync(oversized, Ct))!.State == JobState.Succeeded, "the oversized job succeeded");
        await stop.CancelAsync();
        await Task.WhenAll(table, pacing);

        ids.Select((id, i) => read[id]).Should().Equal(Enumerable.Range(0, Count).Select(i => new ResultPoint(i, -i)));
        unstored.Should().BeEmpty("the result is written by the statement that marks the job succeeded");
        (await FluentActions.Awaiting(() => reader.Client.GetResultAsync<string>(oversized, Ct)).Should().ThrowAsync<JobResultNotStoredException>()
            .WithMessage("*its result of 62 bytes was larger than*")).Which.Size.Should().Be(62);
        (await readerStore.GetJobResultAsync(oversized, Ct)).Should().Be(StoredResult.Dropped(62), "the mark is read on any node");
        worker.Logged("JobResultDroppedForSize").Should().ContainSingle("the node that ran it warns, once");
        reader.Logged("JobResultDroppedForSize").Should().BeEmpty();
    }
}
