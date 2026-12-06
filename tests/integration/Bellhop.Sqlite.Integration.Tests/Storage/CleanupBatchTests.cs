using System.Globalization;
using Bellhop.Nodes;
using Microsoft.Extensions.Time.Testing;

namespace Bellhop.Sqlite.Tests.Storage;

/// <summary>
/// Each retention cleanup the node runs on SQLite removes at most the count it asks for per call, the duty's
/// CleanupBatchSize of 500 or a lower count, and calls repeated until one removes nothing remove every expired record
/// and nothing else: expired jobs, batches (counted by their members), missed recurring instants and node samples. The
/// store's clock is a fake one, and the records are stored at times before it. The pause between calls is the duty's, on
/// the node's clock, which the core's retention tests prove.
/// </summary>
public sealed class CleanupBatchTests
{
    private const int _expired = 1_234;
    private const int _kept = 10;
    private static readonly TimeSpan _week = TimeSpan.FromDays(7);
    private static readonly TimeSpan _month = TimeSpan.FromDays(30);
    private static readonly DateTimeOffset _now = new(2026, 11, 30, 12, 0, 0, TimeSpan.Zero);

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
    [Trait("Req", "TECH-42")]
    public async Task MoreExpiredRecordsThanABatch_AreRemovedAtMostTheCountAskedPerCall_UntilACallRemovesNone(string cleanup, int batch)
    {
        await using var db = SqliteTestDatabase.Create();
        var store = db.CreateStore(clock: new FakeTimeProvider(_now));
        await store.MigrateAsync(Ct);
        var (expiredSql, keptSql, remaining) = Seed(cleanup);
        await db.ExecuteAsync(expiredSql);
        await db.ExecuteAsync(keptSql);

        var removed = new List<int>();
        for (var call = 0; call < 50 && (removed.Count == 0 || removed[^1] > 0); call++)
        {
            removed.Add(cleanup switch
            {
                "jobs" => (await store.RemoveExpiredJobsAsync(_week, _week, _month, batch, "cleaner", Ct)).Jobs.Count,
                "batches" => (await store.RemoveExpiredBatchesAsync(_week, _week, _month, batch, "cleaner", Ct)).Sum(r => r.Members.Count),
                "missed instants" => await store.RemoveExpiredRecurringMissesAsync(_month, batch, Ct),
                _ => await store.RemoveNodeSamplesAsync(_now - _week, batch, Ct),
            });
        }

        var full = Enumerable.Repeat(batch, _expired / batch);
        removed.Should().Equal(
            [.. full, _expired % batch, 0],
            "each call removes a full batch of {0} while more than one is left, then the rest, then none", batch);
        (await db.ReadAsync(remaining)).Should().Equal([_kept.ToString(CultureInfo.InvariantCulture)], "only the records not yet expired are left");
    }

    /// <summary>
    /// The statements that store <see cref="_expired"/> records past their retention and <see cref="_kept"/> within it, and
    /// the count of what is left: jobs that succeeded 8 days ago and 1; batches of one member each, succeeded 8 days ago
    /// and 1, so a batch's members count one per batch; instants missed 31 days ago and 1; samples taken 8 days ago and 1.
    /// </summary>
    private static (string Expired, string Kept, string Remaining) Seed(string cleanup) => cleanup switch
    {
        "jobs" => (Jobs(_expired, 8, batched: false), Jobs(_kept, 1, batched: false), "SELECT count(*) FROM \"bellhop_jobs\""),
        "batches" => (Jobs(_expired, 8, batched: true), Jobs(_kept, 1, batched: true), "SELECT count(*) FROM \"bellhop_batches\""),
        "missed instants" => (Misses(_expired, 31), Misses(_kept, 1), "SELECT count(*) FROM \"bellhop_recurring_misses\""),
        _ => (Samples(_expired, 8), Samples(_kept, 1), "SELECT count(*) FROM \"bellhop_node_samples\""),
    };

    private static string Count(int count) =>
        FormattableString.Invariant($"WITH RECURSIVE g(n) AS (SELECT 1 UNION ALL SELECT n + 1 FROM g WHERE n < {count})");

    private static long DaysAgo(int days) => (_now - TimeSpan.FromDays(days)).UtcTicks;

    private static string Jobs(int count, int daysAgo, bool batched) => FormattableString.Invariant(
        $"""
        CREATE TEMP TABLE seeded AS SELECT
            (SELECT coalesce(max(id), 0) FROM "bellhop_jobs") AS last_job, (SELECT coalesce(max(id), 0) FROM "bellhop_batches") AS last_batch;
        {(batched ? $"{Count(count)} INSERT INTO \"bellhop_batches\" (namespace, name, state, member_count, created_at) SELECT 'default', 'batch', 1, 1, {DaysAgo(daysAgo)} FROM g;" : "")}
        {Count(count)}
        INSERT INTO "bellhop_jobs" (namespace, name, queue, priority, state, payload, created_at, max_attempts, retry_delay_ticks, timeout_ticks, batch_id)
        SELECT 'default', 'PlainJob', 'default', 0, 3, '{"{}"}', {DaysAgo(daysAgo)}, 5, '[]', 0, {(batched ? "(SELECT last_batch FROM seeded) + n" : "NULL")}
        FROM g;
        INSERT INTO "bellhop_job_transitions" (job_id, from_state, to_state, at, node, reason)
        SELECT id, 2, 3, {DaysAgo(daysAgo)}, 'seed', 3 FROM "bellhop_jobs" WHERE id > (SELECT last_job FROM seeded);
        DROP TABLE seeded;
        """);

    private static string Misses(int count, int daysAgo) => FormattableString.Invariant(
        $"""
        {Count(count)}
        INSERT INTO "bellhop_recurring_misses" (namespace, name, first_missed, last_missed, missed_count, dropped_count, recorded_at,
            occurrence_ids, occurrence_states, occurrence_skip_reasons, occurrence_scheduled_for, occurrence_job_ids)
        SELECT 'default', 'nightly', {DaysAgo(daysAgo)}, {DaysAgo(daysAgo)}, 1, 0, {DaysAgo(daysAgo)} - n * {TimeSpan.TicksPerSecond},
            '[]', '[]', '[]', '[]', '[]'
        FROM g
        """);

    private static string Samples(int count, int daysAgo) => FormattableString.Invariant(
        $"""
        {Count(count)}
        INSERT INTO "bellhop_node_samples" (namespace, node, taken_at, cpu, working_set, gc_heap, thread_pool_queue, in_flight)
        SELECT 'default', 'node-' || (n % 5), {DaysAgo(daysAgo)} - n * {TimeSpan.TicksPerSecond}, 0.1, 1, 1, 0, 0
        FROM g
        """);
}
