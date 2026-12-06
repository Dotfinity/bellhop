using Bellhop.Nodes;

namespace Bellhop.SqlServer.Tests.Storage;

/// <summary>
/// Each retention cleanup the node runs on SQL Server removes at most the count it asks for per call, the duty's
/// CleanupBatchSize of 500 or a lower count, and calls repeated until one removes nothing remove every expired record
/// and nothing else: expired jobs, batches (counted by their members), missed recurring instants and node samples. The
/// pause between calls is the duty's, on the node's clock, which the core's retention tests prove.
/// </summary>
public sealed class CleanupBatchTests(SqlServerServer server)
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
    [Trait("Req", "TECH-40")]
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
        (await db.ScalarAsync<int>(remaining)).Should().Be(_kept, "only the records not yet expired are left");
    }

    /// <summary>
    /// The statements that store <see cref="_expired"/> records past their retention and <see cref="_kept"/> within it, and
    /// the count of what is left: jobs that succeeded 8 days ago and 1; batches of one member each, succeeded 8 days ago
    /// and 1, so a batch's members count one per batch; instants missed 31 days ago and 1; samples taken 8 days ago and 1.
    /// </summary>
    private static (string Expired, string Kept, string Remaining) Seed(string cleanup) => cleanup switch
    {
        "jobs" => (Jobs(_expired, 8, batched: false), Jobs(_kept, 1, batched: false), "SELECT COUNT(*) FROM bellhop.jobs"),
        "batches" => (Jobs(_expired, 8, batched: true), Jobs(_kept, 1, batched: true), "SELECT COUNT(*) FROM bellhop.batches"),
        "missed instants" => (Misses(_expired, 31), Misses(_kept, 1), "SELECT COUNT(*) FROM bellhop.recurring_misses"),
        _ => (Samples(_expired, 8), Samples(_kept, 1), "SELECT COUNT(*) FROM bellhop.node_samples"),
    };

    private static string Numbers(int count) => FormattableString.Invariant(
        $"WITH n AS (SELECT TOP ({count}) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS g FROM sys.all_objects AS a CROSS JOIN sys.all_objects AS b)");

    // A batch's members are given the ids the batches were just given: one insert draws them from the identity in a row.
    private static string Jobs(int count, int daysAgo, bool batched) => FormattableString.Invariant(
        $"""
        DECLARE @at datetime2(7) = DATEADD(day, -{daysAgo}, SYSUTCDATETIME());
        DECLARE @last_job bigint = COALESCE((SELECT MAX(id) FROM bellhop.jobs), 0);
        DECLARE @last_batch bigint = COALESCE((SELECT MAX(id) FROM bellhop.batches), 0);
        {(batched ? $"{Numbers(count)} INSERT INTO bellhop.batches (name, state, member_count, created_at) SELECT N'batch', 1, 1, @at FROM n;" : "")}
        {Numbers(count)}
        INSERT INTO bellhop.jobs (name, queue, priority, state, payload, created_at, max_attempts, retry_delay_ticks, timeout_ticks, batch_id)
        SELECT N'PlainJob', N'default', 0, 3, N'{"{}"}', @at, 5, N'[]', 0, {(batched ? "@last_batch + g" : "NULL")}
        FROM n;
        INSERT INTO bellhop.job_transitions (job_id, from_state, to_state, at, node, reason)
        SELECT id, 2, 3, @at, N'seed', 3 FROM bellhop.jobs WHERE id > @last_job;
        """);

    private static string Misses(int count, int daysAgo) => FormattableString.Invariant(
        $"""
        DECLARE @at datetime2(7) = DATEADD(day, -{daysAgo}, SYSUTCDATETIME());
        {Numbers(count)}
        INSERT INTO bellhop.recurring_misses (name, first_missed, last_missed, missed_count, dropped_count, recorded_at, occurrence_ids,
            occurrence_states, occurrence_skip_reasons, occurrence_scheduled_for, occurrence_job_ids)
        SELECT N'nightly', @at, @at, 1, 0, DATEADD(second, -g, @at), N'[]', N'[]', N'[]', N'[]', N'[]'
        FROM n
        """);

    private static string Samples(int count, int daysAgo) => FormattableString.Invariant(
        $"""
        DECLARE @at datetime2(7) = DATEADD(day, -{daysAgo}, SYSUTCDATETIME());
        {Numbers(count)}
        INSERT INTO bellhop.node_samples (namespace, node, taken_at, cpu, working_set, gc_heap, thread_pool_queue, in_flight)
        SELECT N'default', CONCAT(N'node-', g % 5), DATEADD(second, -g, @at), 0.1, 1, 1, 0, 0
        FROM n
        """);
}
