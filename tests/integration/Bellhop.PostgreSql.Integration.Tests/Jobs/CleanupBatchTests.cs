using Bellhop.Nodes;
using Bellhop.PostgreSql.Schema;
using NpgsqlTypes;

namespace Bellhop.PostgreSql.Tests.Jobs;

/// <summary>
/// Each retention cleanup the node runs on PostgreSQL removes at most the count it asks for per call, the duty's
/// CleanupBatchSize of 500 or a lower count, and calls repeated until one removes nothing remove every expired record
/// and nothing else: expired jobs, batches (counted by their members), missed recurring instants and node samples. The
/// pause between calls is the duty's, on the node's clock, which the core's retention tests prove.
/// </summary>
public sealed class CleanupBatchTests(PostgresServer server)
{
    private const int _expired = 1_234;
    private const int _kept = 10;
    private static readonly TimeSpan _week = TimeSpan.FromDays(7);
    private static readonly TimeSpan _month = TimeSpan.FromDays(30);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static TheoryData<string, int> Cleanups => new()
    {
        { "jobs", RetentionCleanupDuty.BatchSize },
        { "jobs", 120 },
        { "batches", RetentionCleanupDuty.BatchSize },
        { "batches", 120 },
        { "missed instants", RetentionCleanupDuty.BatchSize },
        { "missed instants", 120 },
        { "node samples", RetentionCleanupDuty.BatchSize },
        { "node samples", 120 },
    };

    [Theory]
    [MemberData(nameof(Cleanups))]
    [Trait("Req", "NFR-15")]
    [Trait("Req", "REQ-109")]
    [Trait("Req", "REQ-145")]
    [Trait("Req", "REQ-192")]
    [Trait("Req", "REQ-343")]
    [Trait("Req", "TECH-37")]
    public async Task MoreExpiredRecordsThanABatch_AreRemovedAtMostTheCountAskedPerCall_UntilACallRemovesNone(string cleanup, int batch)
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var (expiredSql, keptSql, remaining) = Seed(cleanup);
        await db.ExecuteAsync(expiredSql);
        await db.ExecuteAsync(keptSql);
        var before = await db.NowAsync() - _week;

        var removed = new List<int>();
        for (var call = 0; call < 50 && (removed.Count == 0 || removed[^1] > 0); call++)
        {
            removed.Add(cleanup switch
            {
                "jobs" => (await store.RemoveExpiredJobsAsync(_week, _week, _month, batch, "cleaner", Ct)).Jobs.Count,
                "batches" => (await store.RemoveExpiredBatchesAsync(_week, _week, _month, batch, "cleaner", Ct)).Sum(r => r.Members.Count),
                "missed instants" => await store.RemoveExpiredRecurringMissesAsync(_month, batch, Ct),
                _ => await store.RemoveNodeSamplesAsync(before, batch, Ct),
            });
        }

        var full = Enumerable.Repeat(batch, _expired / batch);
        removed.Should().Equal(
            [.. full, _expired % batch, 0],
            "each call removes a full batch of {0} while more than one is left, then the rest, then none", batch);
        (await db.ScalarAsync<long>(remaining)).Should().Be(_kept, "only the records not yet expired are left");
    }

    /// <summary>
    /// The schemas the store runs on: version 19, the oldest it accepts, which lacks job_transitions_finished, and the
    /// latest.
    /// </summary>
    public static TheoryData<int> Schemas => new() { 19, EmbeddedMigrations.ExpectedVersion };

    /// <summary>
    /// The lock of expired jobs locks at most the count asked for per state, whatever plan reads the finished transitions:
    /// walked in order through job_transitions_finished on the latest schema, or sorted on version 19, which lacks that
    /// index. A lock above the walk's sort would lock every expired job before the limit applies.
    /// </summary>
    [Theory]
    [MemberData(nameof(Schemas))]
    [Trait("Req", "NFR-15")]
    [Trait("Req", "REQ-109")]
    [Trait("Req", "TECH-37")]
    public async Task TheExpiredJobsLock_LocksAtMostTheCountAsked_OnEverySchemaTheStoreRunsOn(int version)
    {
        const int Batch = 120;
        await using var db = await server.CreateDatabaseAsync();
        await ReleaseBefore.MigrateToAsync(db, version);
        await db.ExecuteAsync(Jobs(_expired, "8 days", batched: false));
        await db.ExecuteAsync("ANALYZE");

        await using var connection = await db.OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync(Ct);
        var plan = await QueryPlan.ExplainAsync(
            connection,
            InventoryCases.Sql.LockExpiredJobs,
            "ANALYZE",
            p =>
            {
                p.AddWithValue("succeeded_retention", NpgsqlDbType.Interval, _week);
                p.AddWithValue("cancelled_retention", NpgsqlDbType.Interval, _week);
                p.AddWithValue("dead_lettered_retention", NpgsqlDbType.Interval, _month);
                p.AddWithValue("max_count", NpgsqlDbType.Integer, Batch);
            },
            transaction);
        await transaction.RollbackAsync(Ct);

        plan.ActualRows.Should().Be(Batch, "the batch is full: {0}", plan.Describe());
        plan.Nodes.Where(static n => QueryPlan.Text(n, "Node Type") == "LockRows")
            .Sum(static n => n.GetProperty("Actual Rows").GetDouble() * n.GetProperty("Actual Loops").GetDouble())
            .Should().BeLessThanOrEqualTo(Batch, "the walk stops once it has locked the batch: {0}", plan.Describe());
    }

    /// <summary>
    /// The statements that store <see cref="_expired"/> records past their retention and <see cref="_kept"/> within it, and
    /// the count of what is left: jobs that succeeded 8 days ago and 1; batches of one member each, succeeded 8 days ago
    /// and 1, so a batch's members count one per batch; instants missed 31 days ago and 1; samples taken 8 days ago and 1.
    /// </summary>
    private static (string Expired, string Kept, string Remaining) Seed(string cleanup) => cleanup switch
    {
        "jobs" => (Jobs(_expired, "8 days", batched: false), Jobs(_kept, "1 day", batched: false), "SELECT count(*) FROM bellhop.jobs"),
        "batches" => (Jobs(_expired, "8 days", batched: true), Jobs(_kept, "1 day", batched: true), "SELECT count(*) FROM bellhop.batches"),
        "missed instants" => (Misses(_expired, "31 days"), Misses(_kept, "1 day"), "SELECT count(*) FROM bellhop.recurring_misses"),
        _ => (Samples(_expired, "8 days"), Samples(_kept, "1 day"), "SELECT count(*) FROM bellhop.node_samples"),
    };

    private static string Jobs(int count, string ago, bool batched) => FormattableString.Invariant(
        $"""
        CREATE TEMPORARY TABLE seeded AS SELECT coalesce(max(id), 0) AS last FROM bellhop.jobs;
        {(batched ? $"INSERT INTO bellhop.batches (name, state, member_count, created_at) SELECT 'batch', 1, 1, now() - interval '{ago}' FROM generate_series(1, {count});" : "")}
        INSERT INTO bellhop.jobs (name, queue, priority, state, payload, created_at, max_attempts, retry_delay_ticks, timeout_ticks, batch_id)
        SELECT 'PlainJob', 'default', 0, 3, '{"{}"}', now() - interval '{ago}', 5, ARRAY[]::bigint[], 0,
            {(batched ? "(SELECT max(id) FROM bellhop.batches) - " + count.ToString(System.Globalization.CultureInfo.InvariantCulture) + " + g" : "NULL")}
        FROM generate_series(1, {count}) AS g;
        INSERT INTO bellhop.job_transitions (job_id, from_state, to_state, at, node, reason)
        SELECT id, 2, 3, now() - interval '{ago}', 'seed', 3 FROM bellhop.jobs WHERE id > (SELECT last FROM seeded);
        DROP TABLE seeded;
        """);

    private static string Misses(int count, string ago) => FormattableString.Invariant(
        $"""
        INSERT INTO bellhop.recurring_misses (name, first_missed, last_missed, missed_count, dropped_count, recorded_at, occurrence_ids,
            occurrence_states, occurrence_skip_reasons, occurrence_scheduled_for, occurrence_job_ids)
        SELECT 'nightly', now() - interval '{ago}', now() - interval '{ago}', 1, 0, now() - interval '{ago}' - g * interval '1 second',
            ARRAY[]::bigint[], ARRAY[]::integer[], ARRAY[]::integer[], ARRAY[]::timestamptz[], ARRAY[]::bigint[]
        FROM generate_series(1, {count}) AS g
        """);

    private static string Samples(int count, string ago) => FormattableString.Invariant(
        $"""
        INSERT INTO bellhop.node_samples (namespace, node, taken_at, cpu, working_set, gc_heap, thread_pool_queue, in_flight)
        SELECT 'default', 'node-' || (g % 5), now() - interval '{ago}' - g * interval '1 second', 0.1, 1, 1, 0, 0
        FROM generate_series(1, {count}) AS g
        """);
}
