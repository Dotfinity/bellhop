using System.Globalization;
using Bellhop.Jobs;
using Bellhop.PostgreSql.Storage;
using Bellhop.Storage;
using Npgsql;
using NpgsqlTypes;

namespace Bellhop.PostgreSql.Tests.Performance;

/// <summary>
/// The plans of the statements that delete a job's index entries by its id, at volume: many jobs, each with a tag and a
/// correlation id. The table's primary key starts with the index name and value, so only the index by job id serves
/// those deletes; without it each one scans every entry. The plans run in transactions that are rolled back, since the
/// statements write. Seeding the rows loads the server, so the class runs with the measurements.
/// </summary>
[Collection(Measurements.Name)]
public sealed class JobIndexPlanTests(PostgresServer server)
{
    private const int _jobs = 200_000;
    private const string _jobIdIndex = "job_index_job";

    private static readonly StoreSql _sql = new("bellhop");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "NFR-15")]
    [Trait("Req", "REQ-144")]
    [Trait("Req", "TECH-37")]
    public async Task DeletingAJob_RemovesItsIndexEntriesThroughTheIndexByJobId_AndScansNoTable()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        await SeedAsync(db);
        var id = await db.ScalarAsync<long>($"SELECT max(id) FROM bellhop.jobs WHERE state = {(int)JobState.Succeeded}");

        await using var connection = await db.OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync(Ct);
        var plan = await QueryPlan.ExplainAsync(
            connection,
            _sql.DeleteJob,
            "ANALYZE, BUFFERS",
            p =>
            {
                p.AddWithValue("id", NpgsqlDbType.Bigint, id);
                p.AddWithValue("job_id", NpgsqlDbType.Text, id.ToString("D19", CultureInfo.InvariantCulture));
            },
            transaction);
        await transaction.RollbackAsync(Ct);

        Report("DeleteJob", plan);
        ShouldDeleteEntriesByJobId(plan);
        // The entries' delete, not the plan's top node: a data-modifying CTE's buffers are not counted in the node above it.
        var unindex = plan.ScansOf("job_index").Single(n => QueryPlan.Text(n, "Node Type") == "ModifyTable");
        (unindex.GetProperty("Shared Hit Blocks").GetInt64() + unindex.GetProperty("Shared Read Blocks").GetInt64())
            .Should().BeLessThanOrEqualTo(40, "deleting one job's two entries reads a few pages, not the table's {0} entries: {1}", _jobs * 2, plan.Describe());
    }

    [Fact]
    [Trait("Req", "NFR-15")]
    [Trait("Req", "REQ-145")]
    [Trait("Req", "TECH-37")]
    public async Task RemovingExpiredJobs_RemovesTheirIndexEntriesThroughTheIndexByJobId_AndScansNoTable()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        await SeedAsync(db);

        await using var connection = await db.OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync(Ct);
        var expired = new List<long>();
        await using (var command = new NpgsqlCommand(_sql.LockExpiredJobs, connection, transaction))
        {
            Retention(command.Parameters);
            command.Parameters.AddWithValue("max_count", NpgsqlDbType.Integer, 500);
            command.Parameters.AddWithValue("namespace", NpgsqlDbType.Text, StoreNamespace.Default);
            await using var reader = await command.ExecuteReaderAsync(Ct);
            while (await reader.ReadAsync(Ct))
            {
                expired.Add(reader.GetInt64(0));
            }
        }

        expired.Should().HaveCount(500, "the seed has many jobs past their retention");
        var plan = await QueryPlan.ExplainAsync(
            connection,
            _sql.RemoveExpiredJobs,
            "ANALYZE, BUFFERS",
            p =>
            {
                Retention(p);
                p.AddWithValue("ids", NpgsqlDbType.Array | NpgsqlDbType.Bigint, expired.ToArray());
            },
            transaction);
        await transaction.RollbackAsync(Ct);

        Report("RemoveExpiredJobs", plan);
        ShouldDeleteEntriesByJobId(plan);
        plan.ActualRows.Should().Be(500, "every locked job is still expired");
    }

    private static void ShouldDeleteEntriesByJobId(QueryPlan plan)
    {
        plan.Nodes.Select(n => QueryPlan.Text(n, "Node Type")).Should().NotContain("Seq Scan", plan.Describe());
        plan.Nodes.Should().Contain(n => QueryPlan.Text(n, "Index Name") == _jobIdIndex, "the entries are found by the job's id: {0}", plan.Describe());
    }

    /// <summary>
    /// Seeds the default schema with jobs in every finished state and some enqueued, up to 20 days old, each with one
    /// transition at its creation, a tag shared by many jobs and a correlation id of its own.
    /// </summary>
    private static async Task SeedAsync(TestDatabase db)
    {
        var (enqueued, succeeded, deadLettered, cancelled) =
            ((int)JobState.Enqueued, (int)JobState.Succeeded, (int)JobState.DeadLettered, (int)JobState.Cancelled);
        await db.ExecuteAsync(FormattableString.Invariant(
            $"""
            INSERT INTO bellhop.jobs (name, queue, priority, state, payload, created_at, enqueued_at, enqueue_order, max_attempts, retry_delay_ticks, timeout_ticks)
            SELECT 'PlainJob', 'default', 0, s.state, '{"{}"}', now() - (g % 20) * interval '1 day',
                CASE WHEN s.state = {enqueued} THEN now() END, CASE WHEN s.state = {enqueued} THEN nextval('bellhop.enqueue_order') END,
                5, ARRAY[]::bigint[], 0
            FROM generate_series(1, {_jobs}) AS g
            CROSS JOIN LATERAL (SELECT CASE g % 10 WHEN 0 THEN {enqueued} WHEN 1 THEN {deadLettered} WHEN 2 THEN {cancelled} ELSE {succeeded} END AS state) AS s;

            INSERT INTO bellhop.job_transitions (job_id, from_state, to_state, at, node, reason)
            SELECT id, NULL, state, created_at, 'seed', 0 FROM bellhop.jobs;

            INSERT INTO bellhop.job_index (index_name, value, job_id)
            SELECT '{IJobIndex.TagIndex}', 'team-' || (id % 50), lpad(id::text, 19, '0') FROM bellhop.jobs
            UNION ALL
            SELECT '{IJobIndex.CorrelationIdIndex}', 'order-' || id, lpad(id::text, 19, '0') FROM bellhop.jobs;

            ANALYZE bellhop.jobs;
            ANALYZE bellhop.job_transitions;
            ANALYZE bellhop.job_index;
            """));
        TestContext.Current.TestOutputHelper?.WriteLine(
            $"seeded {await db.ScalarAsync<long>("SELECT count(*) FROM bellhop.jobs")} jobs and {await db.ScalarAsync<long>("SELECT count(*) FROM bellhop.job_index")} index entries");
    }

    /// <summary>The retentions the node uses by default: 7 days for a succeeded or cancelled job, 30 for a dead letter.</summary>
    private static void Retention(NpgsqlParameterCollection p)
    {
        p.AddWithValue("succeeded_retention", NpgsqlDbType.Interval, TimeSpan.FromDays(7));
        p.AddWithValue("cancelled_retention", NpgsqlDbType.Interval, TimeSpan.FromDays(7));
        p.AddWithValue("dead_lettered_retention", NpgsqlDbType.Interval, TimeSpan.FromDays(30));
    }

    private static void Report(string name, QueryPlan plan) =>
        TestContext.Current.TestOutputHelper?.WriteLine(
            string.Create(CultureInfo.InvariantCulture, $"{name}: {plan.ExecutionMilliseconds:F1} ms, {plan.Buffers} buffers, {plan.ActualRows} rows\n{plan.Describe()}"));
}
