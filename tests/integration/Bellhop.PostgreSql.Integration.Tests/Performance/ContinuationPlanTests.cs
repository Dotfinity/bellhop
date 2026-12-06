using Bellhop.Jobs;
using Bellhop.PostgreSql.Storage;
using NpgsqlTypes;

namespace Bellhop.PostgreSql.Tests.Performance;

/// <summary>
/// The plan of the statement every write that finishes a job runs to resolve its continuations, at volume: most jobs
/// have none, so for them it must cost a few index probes, not a walk of the jobs table, however many jobs and awaiting
/// continuations of other parents the table holds. The plan runs in a transaction that is rolled back, since the
/// statement writes what it resolves. Seeding the rows loads the server, so the class runs with the measurements.
/// </summary>
[Collection(Measurements.Name)]
public sealed class ContinuationPlanTests(PostgresServer server)
{
    private const int _jobs = 100_000;

    private static readonly StoreSql _sql = new("bellhop");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "REQ-171")]
    [Trait("Req", "TECH-37")]
    public async Task ResolvingTheContinuationsOfAJobThatHasNone_IsIndexProbesOnly_AmongManyJobsAndAwaitingContinuations()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var parent = await PostgresJobs.InStateAsync(db, store, JobState.Succeeded);
        var succeeded = (int)JobState.Succeeded;
        var awaiting = (int)JobState.Awaiting;

        // Half are finished jobs and half awaiting continuations of every condition, each the child of the row after it, so
        // the table and its index of awaiting continuations are both large and none of them continues the parent.
        await db.ExecuteAsync(
            $"""
            INSERT INTO bellhop.jobs (name, queue, priority, state, payload, created_at, max_attempts, retry_delay_ticks, timeout_ticks, parent_id, continuation_condition)
            SELECT 'PlainJob', 'default', 0,
                CASE WHEN g % 2 = 0 THEN {succeeded} ELSE {awaiting} END,
                '{"{}"}', now(), 5, ARRAY[]::bigint[], 0,
                lpad(({PostgresJobs.Number(parent)} + g + 1)::text, 19, '0'),
                CASE WHEN g % 2 = 0 THEN NULL ELSE g % 3 END
            FROM generate_series(1, {_jobs}) AS g;
            ANALYZE bellhop.jobs;
            """);

        await using var connection = await db.OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync(Ct);
        var plan = await QueryPlan.ExplainAsync(
            connection,
            _sql.ResolveContinuations,
            "ANALYZE, BUFFERS",
            p =>
            {
                p.AddWithValue("ids", NpgsqlDbType.Array | NpgsqlDbType.Bigint, new[] { long.Parse(PostgresJobs.Number(parent), System.Globalization.CultureInfo.InvariantCulture) });
                p.AddWithValue("node", NpgsqlDbType.Text, "node-a");
                p.AddWithValue("channel", NpgsqlDbType.Text, "bellhop");
            },
            transaction);
        await transaction.RollbackAsync(Ct);

        TestContext.Current.TestOutputHelper?.WriteLine($"{plan.ExecutionMilliseconds:F1} ms, {plan.Buffers} buffers:\n{plan.Describe()}");
        plan.Nodes.Select(n => QueryPlan.Text(n, "Node Type")).Should().NotContain("Seq Scan", plan.Describe());
        plan.ActualRows.Should().Be(0, "the job has no continuation to resolve");
        plan.Buffers.Should().BeLessThanOrEqualTo(30, "a few pages of two indexes, not the table's thousands");
    }
}
