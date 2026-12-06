using System.Globalization;
using Microsoft.Data.Sqlite;

namespace Bellhop.Sqlite.Tests.TestSupport;

/// <summary>
/// Fills the default schema as a busy store of <see cref="Jobs"/> jobs looks after a month, in two halves of the same
/// shape: half 0 stores the even ids, half 1 the odd ones, so after the first the store holds half as many of everything
/// that grows with use, spread over the same 30 days, and ids still rise with creation time. No statistics are gathered,
/// as the store gathers none: SQLite plans every statement without them.
/// </summary>
/// <remarks>
/// Every value follows from the row's id through <c>h(id, k)</c>, a 64-bit mix the seed's connection defines, so the seed is
/// the same on every run: jobs in every state, in two namespaces, of a few common names and many rare ones, in a few
/// common queues and 150 small ones, some with a parent (one parent with about a thousand children), a tag, a correlation
/// id, a concurrency key, a captured log or a batch; each with its transitions (created, claimed, finished), so retention
/// has a backlog at the default retentions and nothing at long ones. Besides jobs: node records, most of them stale,
/// node samples (of nodes with a record, of client-only nodes without one, and of nodes gone for days), recurring jobs
/// with occurrences and last outcomes (one with 20,000 occurrences), missed instants, launches, notification
/// deliveries with their lease and rules, the API keys of two dashboards, queue settings and throttle keys. Times are
/// UTC ticks, as the store keeps them.
/// </remarks>
internal static class InventorySeed
{
    /// <summary>The jobs stored once both halves are seeded.</summary>
    public const int Jobs = 1_000_000;

    /// <summary>The job about a thousand others name as their parent.</summary>
    public const long FanOutParent = 2;

    /// <summary>One of 20 queues that hold a fifth of the jobs between them.</summary>
    public const string SmallQueue = "queue-3";

    /// <summary>The recurring job with 20,000 occurrences.</summary>
    public const string BusyRecurringJob = "recurring-busy";

    private static readonly string[] _statements =
    [
        "CREATE TEMP TABLE seq (n INTEGER PRIMARY KEY)",
        "WITH RECURSIVE g(n) AS (SELECT 1 UNION ALL SELECT n + 1 FROM g WHERE n < @n / 2) INSERT INTO seq SELECT n FROM g",
        """
        CREATE TEMP TABLE seed (id INTEGER PRIMARY KEY, ns TEXT, hs INTEGER, hn INTEGER, hq INTEGER, hx INTEGER, hy INTEGER,
            created_at INTEGER, batch INTEGER, state INTEGER, name TEXT, queue TEXT)
        """,
        """
        INSERT INTO seed (id, ns, hs, hn, hq, hx, hy, created_at)
        SELECT id, CASE WHEN h(id, 2) % 5 = 4 THEN 'other' ELSE 'default' END, h(id, 1) % 10000, h(id, 3) % 1000, h(id, 4) % 1000,
            h(id, 5), h(id, 6), @anchor - 30 * @day + id * (30 * @day / @n)
        FROM (SELECT n * 2 - @half AS id FROM seq)
        """,
        "UPDATE seed SET batch = CASE WHEN id % 1000 < 20 THEN (id / 1000) * 2 + (id % 2) + 1 END",
        // States: 60% succeeded, 5% dead-lettered, 3% cancelled, 10% enqueued, 4% scheduled, 0.2% processing, 2% failed,
        // 1% awaiting, 0.3% unroutable, the rest succeeded. A batch's members are in the states its own state allows.
        """
        UPDATE seed SET
            state = CASE
                WHEN batch IS NOT NULL AND id / 1000 % 4 = 0 THEN 1
                WHEN batch IS NOT NULL AND id / 1000 % 4 IN (1, 2) THEN 3
                WHEN batch IS NOT NULL THEN CASE WHEN hs % 2 = 0 THEN 3 ELSE 5 END
                WHEN hs < 6000 THEN 3 WHEN hs < 6500 THEN 5 WHEN hs < 6800 THEN 6 WHEN hs < 7800 THEN 1 WHEN hs < 8200 THEN 0
                WHEN hs < 8220 THEN 2 WHEN hs < 8420 THEN 4 WHEN hs < 8520 THEN 7 WHEN hs < 8550 THEN 8 ELSE 3 END,
            name = CASE WHEN hx % 250000 = 11 THEN 'rare-job' WHEN hn < 500 THEN 'send-email' WHEN hn < 800 THEN 'process-order'
                WHEN hn < 990 THEN 'task-' || (hn % 40) ELSE 'report-' || (hy % 200) END,
            queue = CASE WHEN hy % 250000 = 13 THEN 'rare-queue' WHEN hq < 700 THEN 'default' WHEN hq < 900 THEN 'queue-' || (hq % 20)
                WHEN hq < 990 THEN 'bulk' ELSE 'q-' || printf('%03d', hx % 150) END,
            ns = CASE WHEN batch IS NOT NULL THEN 'default' ELSE ns END
        """,
        """
        INSERT INTO "bellhop_jobs" (id, namespace, name, queue, priority, state, payload, created_at, scheduled_at, retry_at, enqueued_at,
            enqueue_order, attempt, max_attempts, retry_delay_ticks, timeout_ticks, lease_owner, lease_token, lease_expires_at, parent_id,
            continuation_condition, concurrency_key, batch_id, tags, correlation_id)
        SELECT s.id, s.ns, s.name, s.queue, 0, s.state, '{}', s.created_at,
            CASE WHEN s.state = 0 THEN @anchor + @hour + (s.hy % 86400) * @second END,
            CASE WHEN s.state = 4 THEN @anchor + 10 * @minute + (s.hy % 3600) * @second END,
            CASE WHEN s.state = 1 THEN s.created_at END,
            CASE WHEN s.state = 1 THEN s.id END,
            CASE WHEN s.state IN (2, 3, 4, 5) THEN 1 ELSE 0 END, 5, '[]', 0,
            CASE WHEN s.state = 2 THEN 'worker-1' END,
            CASE WHEN s.state = 2 THEN 'lease-' || s.id END,
            CASE WHEN s.state = 2 THEN @anchor + 5 * @minute END,
            CASE WHEN s.state = 7 THEN printf('%019d', s.id - 2)
                WHEN s.hx % 1000 = 999 THEN printf('%019d', 2)
                WHEN s.hx % 100 < 5 AND s.id >= 512 THEN printf('%019d', (s.id / 512) * 512) END,
            CASE WHEN s.state = 7 THEN 0 END,
            CASE WHEN s.hy % 100 < 2 THEN 'tenant-' || (s.hy / 100 % 300) END,
            s.batch,
            '[' || rtrim(
                CASE WHEN s.hx % 10 < 4 THEN '"team:' || (s.hy % 4) || '",' ELSE '' END
                || CASE WHEN s.hy % 10 = 3 THEN '"customer:' || (s.hx / 10 % 5000) || '",' ELSE '' END
                || CASE WHEN s.hx % 50000 = 7 THEN '"rare:audit",' ELSE '' END, ',') || ']',
            CASE WHEN s.hy % 2 = 0 THEN 'flow-' || (s.id / 8) END
        FROM seed AS s
        ORDER BY s.id
        """,
        // Every job's creation; a claim for each job that ran; the move into its state for each that left the first.
        """
        INSERT INTO "bellhop_job_transitions" (id, job_id, from_state, to_state, at, node, reason, attempt)
        SELECT * FROM (
            SELECT s.id * 4, s.id, NULL, CASE WHEN s.state IN (0, 7) THEN s.state ELSE 1 END, s.created_at, 'seed', 0, NULL
            FROM seed AS s
            UNION ALL
            SELECT s.id * 4 + 1, s.id, 1, 2, s.created_at + @second, 'seed', 2, 1
            FROM seed AS s WHERE s.state IN (2, 3, 4, 5)
            UNION ALL
            SELECT s.id * 4 + 2, s.id, CASE WHEN s.state IN (6, 8) THEN 1 ELSE 2 END, s.state, min(s.created_at + 2 * @minute, @anchor), 'seed',
                CASE s.state WHEN 3 THEN 3 WHEN 4 THEN 6 WHEN 5 THEN 7 WHEN 6 THEN 13 ELSE 4 END,
                CASE WHEN s.state IN (3, 4, 5) THEN 1 END
            FROM seed AS s WHERE s.state IN (3, 4, 5, 6, 8))
        ORDER BY 1
        """,
        """
        INSERT INTO "bellhop_job_index" (index_name, value, job_id, namespace)
        SELECT 'tag', 'team:' || (s.hy % 4), printf('%019d', s.id), s.ns FROM seed AS s WHERE s.hx % 10 < 4
        UNION ALL
        SELECT 'tag', 'customer:' || (s.hx / 10 % 5000), printf('%019d', s.id), s.ns FROM seed AS s WHERE s.hy % 10 = 3
        UNION ALL
        SELECT 'tag', 'rare:audit', printf('%019d', s.id), s.ns FROM seed AS s WHERE s.hx % 50000 = 7
        UNION ALL
        SELECT 'correlation-id', 'flow-' || (s.id / 8), printf('%019d', s.id), s.ns FROM seed AS s WHERE s.hy % 2 = 0
        """,
        // Batch 2k + 1 holds the even members of ids 1000k to 1000k + 19, batch 2k + 2 the odd ones: open, succeeded,
        // succeeded or completed by k % 4.
        """
        INSERT INTO "bellhop_batches" (id, namespace, name, state, member_count, created_at)
        SELECT b, 'default', 'batch-' || b, CASE (b - 1) / 2 % 4 WHEN 0 THEN 0 WHEN 3 THEN 2 ELSE 1 END, 10,
            @anchor - 30 * @day + ((b - 1) / 2 * 1000) * (30 * @day / @n)
        FROM (SELECT (n - 1) * 2 + 1 + @half AS b FROM seq WHERE n <= @n / 1000)
        """,
        """
        INSERT INTO "bellhop_job_log_lines" (job_id, line_no, attempt, logged_at, level, category, message, property_keys, property_values, size)
        SELECT s.id, l.n, 1, s.created_at, 2, 'Seed', 'line ' || l.n, '[]', '[]', 20
        FROM seed AS s CROSS JOIN (SELECT n FROM seq WHERE n <= 3) AS l WHERE s.hy % 100 = 50
        """,
        "DROP TABLE seed",
        // 10,000 node names, of which 100 have a heartbeat in the last 20 seconds and the rest stopped one to 90 days ago.
        // 100 names are client-only nodes, with samples and no record.
        """
        INSERT INTO "bellhop_nodes" (node, namespace, names, recurring_jobs, last_heartbeat_at, stopped_at)
        SELECT 'node-' || printf('%05d', k), CASE WHEN k % 10 IN (3, 6) THEN 'other' ELSE 'default' END, '["send-email"]', '{}', at,
            CASE WHEN NOT recent THEN at END
        FROM (SELECT k, recent, CASE WHEN recent THEN @anchor - (k % 20) * @second
                ELSE @anchor - @day - (k % 89) * @day - (k % 86400) * @second END AS at
            FROM (SELECT k, k % 400 IN (37, 38, 43, 46) AS recent FROM (SELECT n * 2 - @half AS k FROM seq WHERE n <= 5000)))
        WHERE k % 400 NOT IN (101, 102, 103, 104)
        """,
        // A sample every 10 minutes: for 8 days of the running and client-only nodes, for 5.5 days up to 2 days ago of 50 gone.
        """
        INSERT INTO "bellhop_node_samples" (namespace, node, taken_at, cpu, working_set, gc_heap, thread_pool_queue, in_flight, concurrency,
            worker_utilisation)
        SELECT CASE WHEN i.k % 10 IN (3, 6) THEN 'other' ELSE 'default' END, 'node-' || printf('%05d', i.k),
            @anchor - CASE WHEN i.k % 400 IN (200, 201) THEN 2 * @day ELSE 0 END - (s.n - 1) * 10 * @minute,
            0.25, 100000000, 50000000, 0, 1, 8, 0.1
        FROM (SELECT n * 2 - @half AS k FROM seq WHERE n <= 5000) AS i
        JOIN seq AS s ON s.n <= CASE WHEN i.k % 400 IN (200, 201) THEN 792 ELSE 1152 END
        WHERE i.k % 400 IN (37, 38, 43, 46, 101, 102, 103, 104, 200, 201)
        """,
        """
        INSERT INTO "bellhop_recurring_jobs" (name, namespace, origin, state, job_name, schedule, time_mode, misfire_policy, overlap_policy,
            orphan_policy, allow_runtime_override, payload, next_run_at, version)
        SELECT CASE WHEN k = 0 THEN 'recurring-busy' ELSE 'recurring-' || printf('%05d', k) END,
            CASE WHEN k % 4 = 3 THEN 'other' ELSE 'default' END, 1, CASE WHEN k % 10 = 9 THEN 1 ELSE 0 END,
            'send-email', '*/5 * * * *', 0, 0, 0, 0, 0, '{}', @anchor + (k % 300) * @second, k + 1
        FROM (SELECT n * 2 - @half AS k FROM (SELECT 0 AS n UNION ALL SELECT n FROM seq WHERE n <= 1000) WHERE n >= @half)
        """,
        """
        INSERT INTO "bellhop_recurring_occurrences" (id, namespace, name, state, skip_reason, scheduled_for, job_id)
        SELECT i.k * 100 + o.n, CASE WHEN i.k % 4 = 3 THEN 'other' ELSE 'default' END, 'recurring-' || printf('%05d', i.k),
            CASE WHEN o.n % 6 = 0 THEN 2 ELSE 1 END, CASE WHEN o.n % 6 = 0 THEN 0 END, @anchor - (13 - o.n) * @hour,
            CASE WHEN o.n % 6 <> 0 THEN ((i.k * 7919 + o.n) % (@n / 2) + 1) * 2 - @half END
        FROM (SELECT n * 2 - @half AS k FROM seq WHERE n <= 1000) AS i CROSS JOIN (SELECT n FROM seq WHERE n <= 12) AS o
        UNION ALL
        SELECT 10000000 + k, 'default', 'recurring-busy', 1, NULL, @anchor - (20001 - k) * 5 * @minute, ((k * 7919) % (@n / 2) + 1) * 2 - @half
        FROM (SELECT n * 2 - @half AS k FROM seq WHERE n <= 10000)
        """,
        """
        INSERT INTO "bellhop_recurring_outcomes" (name, namespace, kind, occurrence_id, scheduled_for, job_id, at)
        SELECT CASE WHEN k = 0 THEN 'recurring-busy' ELSE 'recurring-' || printf('%05d', k) END,
            CASE WHEN k % 4 = 3 THEN 'other' ELSE 'default' END, 0, k * 100 + 11, @anchor - 2 * @hour,
            ((k * 7919) % (@n / 2) + 1) * 2 - @half, @anchor - 2 * @hour
        FROM (SELECT n * 2 - @half AS k FROM (SELECT 0 AS n UNION ALL SELECT n FROM seq WHERE n <= 1000) WHERE n >= @half)
        """,
        """
        INSERT INTO "bellhop_recurring_misses" (id, namespace, name, first_missed, last_missed, missed_count, dropped_count, recorded_at,
            occurrence_ids, occurrence_states, occurrence_skip_reasons, occurrence_scheduled_for, occurrence_job_ids)
        SELECT k, CASE WHEN k % 4 = 3 THEN 'other' ELSE 'default' END, 'recurring-' || printf('%05d', k % 2000 + 1), at, at, 1, 0, at,
            '[]', '[]', '[]', '[]', '[]'
        FROM (SELECT k, @anchor - 60 * @day + k * (60 * @day / 5000) AS at FROM (SELECT n * 2 - @half AS k FROM seq WHERE n <= 2500))
        """,
        """
        INSERT INTO "bellhop_launches" (id, namespace, kind, job_name, job_id, launched_by, launched_at)
        SELECT k, CASE WHEN k % 4 = 3 THEN 'other' ELSE 'default' END, 0, 'send-email', ((k * 7919) % (@n / 2) + 1) * 2 - @half,
            'operator', @anchor - (1001 - k) * @minute
        FROM (SELECT n * 2 - @half AS k FROM seq WHERE n <= 500)
        """,
        // 2% pending, 8% failed, 10% suppressed, the rest sent.
        """
        INSERT INTO "bellhop_notification_deliveries" (id, rule, subject, state, is_test, is_digest, attempts, created_at, updated_at, node,
            next_attempt_at)
        SELECT k, 'rule-' || (k % 5), 'queue:default',
            CASE WHEN k % 100 < 2 THEN 0 WHEN k % 100 < 10 THEN 3 WHEN k % 100 < 20 THEN 2 ELSE 1 END, 0, 0, 1, at, at, 'seed', at
        FROM (SELECT k, @anchor - (40001 - k) * @minute AS at FROM (SELECT n * 2 - @half AS k FROM seq WHERE n <= 20000))
        """,
        // In each namespace, 600 keys of the dashboard at /jobs and 600 of one at /other; a few active ones are past expiry.
        """
        INSERT INTO "bellhop_api_keys" (namespace, name, scope, key_hash, created_by, dashboard, created_at, expires_at, state)
        SELECT ns, 'key-' || printf('%04d', k) || CASE WHEN d = '/other' THEN '-other' ELSE '' END, k % 2,
            printf('%016x%016x', h(k, length(ns) * 10 + length(d)), h(k, 100 + length(ns) * 10 + length(d))), 'seed', d, @anchor - k * @minute,
            CASE WHEN k % 3 = 1 THEN @anchor + k * @hour WHEN k % 3 = 2 AND (k % 10 >= 8 OR k % 150 = 2) THEN @anchor - k * @minute END,
            CASE WHEN k % 10 = 9 THEN 1 WHEN k % 10 = 8 THEN 2 ELSE 0 END
        FROM (SELECT n * 2 - @half AS k FROM seq WHERE n <= 300)
        CROSS JOIN (SELECT 'default' AS ns UNION ALL SELECT 'other') CROSS JOIN (SELECT '/jobs' AS d UNION ALL SELECT '/other')
        """,
        // Settings, which do not grow with use: written once.
        """
        INSERT INTO "bellhop_queues" (name, is_paused, concurrency_limit)
        SELECT 'queue-' || (n - 1), (n - 1) % 5 = 0, CASE WHEN (n - 1) % 3 = 0 THEN 4 END FROM seq WHERE n <= 15 AND @half = 0
        UNION ALL
        SELECT 'idle-' || (n - 1), 1, NULL FROM seq WHERE n <= 15 AND @half = 0
        """,
        "INSERT INTO \"bellhop_throttles\" (key, concurrency_key_max) SELECT 'tenant-' || (n - 1), 1 + (n - 1) % 5 FROM seq WHERE n <= 300 AND @half = 0",
        // The notifications' lease, held for the day, and the five rules its holder published.
        "INSERT INTO \"bellhop_notification_lease\" (id, token, node, expires_at) SELECT 1, 'lease-seed', 'node-00001', @anchor + @day WHERE @half = 0",
        "INSERT INTO \"bellhop_notification_rule_set\" (id, node, published_at) SELECT 1, 'node-00001', @anchor WHERE @half = 0",
        """
        INSERT INTO "bellhop_notification_rules" (name, "trigger", channel, threshold, window_ticks, tolerance_ticks, template, cooldown_ticks,
            origin, overrides_configuration)
        SELECT 'rule-' || (n - 1), 0, 'ops', NULL, NULL, NULL, NULL, 0, 0, 0 FROM seq WHERE n <= 5 AND @half = 0
        """,
        """
        UPDATE "bellhop_counters" SET value = (SELECT coalesce(max(enqueue_order), 0) FROM "bellhop_jobs") WHERE name = 'enqueue_order';
        UPDATE "bellhop_counters" SET value = (SELECT coalesce(max(version), 0) FROM "bellhop_recurring_jobs") WHERE name = 'recurring_versions'
        """,
        "DROP TABLE seq",
    ];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Seeds half <paramref name="half"/> (0 or 1) of everything, as of <paramref name="anchor"/>, in one transaction.</summary>
    public static async Task SeedAsync(SqliteTestDatabase db, DateTimeOffset anchor, int half)
    {
        await using var connection = await db.OpenAsync();
        connection.CreateFunction<long, long, long>("h", Mix, isDeterministic: true);
        await RunAsync(connection, "PRAGMA synchronous = OFF; PRAGMA cache_size = -1000000; PRAGMA temp_store = MEMORY", anchor, half);
        await using (var transaction = await connection.BeginTransactionAsync(Ct))
        {
            foreach (var statement in _statements)
            {
                await RunAsync(connection, statement, anchor, half, (SqliteTransaction)transaction);
            }

            await transaction.CommitAsync(Ct);
        }

        await RunAsync(connection, "PRAGMA wal_checkpoint(TRUNCATE)", anchor, half);
    }

    /// <summary>A 64-bit mix of a row's id and a stream number, never negative: SplitMix64's finalizer.</summary>
    private static long Mix(long id, long stream)
    {
        unchecked
        {
            var z = (ulong)id * 0x9E3779B97F4A7C15UL + (ulong)stream * 0xD1B54A32D192ED03UL;
            z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
            z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
            return (long)((z ^ (z >> 31)) >> 1);
        }
    }

    private static async Task RunAsync(SqliteConnection connection, string sql, DateTimeOffset anchor, int half, SqliteTransaction? transaction = null)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Transaction = transaction;
        command.CommandTimeout = 600;
        Add(command, "anchor", anchor.UtcTicks);
        Add(command, "n", Jobs);
        Add(command, "half", half);
        Add(command, "day", TimeSpan.TicksPerDay);
        Add(command, "hour", TimeSpan.TicksPerHour);
        Add(command, "minute", TimeSpan.TicksPerMinute);
        Add(command, "second", TimeSpan.TicksPerSecond);
        await command.ExecuteNonQueryAsync(Ct);

        static void Add(SqliteCommand command, string name, long value)
        {
            if (command.CommandText.Contains("@" + name, StringComparison.Ordinal))
            {
                command.Parameters.AddWithValue(name, value);
            }
        }
    }

    /// <summary>A job id as the store presents it: its identity value as 19 digits.</summary>
    public static string Text(long id) => id.ToString("D19", CultureInfo.InvariantCulture);
}
