using Npgsql;
using NpgsqlTypes;

namespace Bellhop.PostgreSql.Tests.TestSupport;

/// <summary>
/// Fills the default schema as a busy store of <see cref="Jobs"/> jobs looks after a month, in two halves of the same
/// shape: half 0 stores the even ids, half 1 the odd ones, so after the first the store holds half as many of everything
/// that grows with use, spread over the same 30 days, and ids still rise with creation time. Statistics are then gathered
/// and the tables vacuumed, as autovacuum would, which is then turned off so it cannot change a count during the reads.
/// </summary>
/// <remarks>
/// Every value follows from the row's id through <c>hashint8extended</c>, so the seed is the same on every run: jobs in
/// every state, in two namespaces, of a few common names and many rare ones, in a few common queues and 150 small ones,
/// some with a parent (one parent with about a thousand children), a tag, a correlation id, a concurrency key, a captured
/// log or a batch; each with its transitions (created, claimed, finished), so retention has a backlog at the default
/// retentions and nothing at long ones. Besides jobs: node records, most of them stale and some of a release before
/// namespaces, node samples (of nodes with a record, of client-only nodes without one, and of nodes gone for days),
/// recurring jobs with occurrences and last outcomes (one with 20,000 occurrences), missed instants, launches,
/// notification deliveries with their lease and rules, the API keys of two dashboards, queue settings and throttle keys.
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

    // The seed gives identities their values, so each sequence is moved past its table's largest, for a later insert.
    private const string _sequences = """
        DO $$
        DECLARE t text;
        BEGIN
            FOREACH t IN ARRAY ARRAY['jobs', 'job_transitions', 'batches', 'recurring_occurrences', 'recurring_misses', 'launches',
                'notification_deliveries'] LOOP
                EXECUTE format('SELECT setval(pg_get_serial_sequence(%L, ''id''), (SELECT coalesce(max(id), 0) + 1 FROM bellhop.%I))',
                    'bellhop.' || t, t);
            END LOOP;
            PERFORM setval('bellhop.enqueue_order', (SELECT coalesce(max(enqueue_order), 0) + 1 FROM bellhop.jobs));
        END $$
        """;

    private const string _noAutovacuum = """
        DO $$
        DECLARE t text;
        BEGIN
            FOR t IN SELECT tablename FROM pg_tables WHERE schemaname = 'bellhop' LOOP
                EXECUTE format('ALTER TABLE bellhop.%I SET (autovacuum_enabled = off)', t);
            END LOOP;
        END $$
        """;

    private static readonly string[] _statements =
    [
        "CREATE TEMPORARY TABLE seed (id bigint, ns text, hs bigint, hn bigint, hq bigint, hx bigint, hy bigint, created_at timestamptz)",
        """
        INSERT INTO seed
        SELECT i.id,
            CASE WHEN abs(hashint8extended(i.id, 2)) % 5 = 4 THEN 'other' ELSE 'default' END AS ns,
            abs(hashint8extended(i.id, 1)) % 10000 AS hs,
            abs(hashint8extended(i.id, 3)) % 1000 AS hn,
            abs(hashint8extended(i.id, 4)) % 1000 AS hq,
            abs(hashint8extended(i.id, 5)) AS hx,
            abs(hashint8extended(i.id, 6)) AS hy,
            @anchor - interval '30 days' + (i.id::float8 / @n) * interval '30 days' AS created_at
        FROM (SELECT g::bigint * 2 - @half AS id FROM generate_series(1, @n / 2) AS g) AS i
        """,
        "ANALYZE seed",
        // States: 60% succeeded, 5% dead-lettered, 3% cancelled, 10% enqueued, 4% scheduled, 0.2% processing, 2% failed,
        // 1% awaiting, 0.3% unroutable, the rest succeeded. A batch's members are in the states its own state allows.
        """
        INSERT INTO bellhop.jobs (id, namespace, name, queue, priority, state, payload, created_at, scheduled_at, retry_at, enqueued_at,
            enqueue_order, attempt, max_attempts, retry_delay_ticks, timeout_ticks, lease_owner, lease_token, lease_expires_at, parent_id,
            continuation_condition, concurrency_key, batch_id, tags, correlation_id)
        OVERRIDING SYSTEM VALUE
        SELECT s.id, CASE WHEN b.batch IS NOT NULL THEN 'default' ELSE s.ns END, n.name, q.queue, 0, st.state, '{}', s.created_at,
            CASE WHEN st.state = 0 THEN @anchor + interval '1 hour' + (s.hy % 86400) * interval '1 second' END,
            CASE WHEN st.state = 4 THEN @anchor + interval '10 minutes' + (s.hy % 3600) * interval '1 second' END,
            CASE WHEN st.state = 1 THEN s.created_at END,
            CASE WHEN st.state = 1 THEN s.id END,
            CASE WHEN st.state IN (2, 3, 4, 5) THEN 1 ELSE 0 END, 5, ARRAY[]::bigint[], 0,
            CASE WHEN st.state = 2 THEN 'worker-1' END,
            CASE WHEN st.state = 2 THEN 'lease-' || s.id END,
            CASE WHEN st.state = 2 THEN @anchor + interval '5 minutes' END,
            CASE WHEN st.state = 7 THEN lpad((s.id - 2)::text, 19, '0')
                WHEN s.hx % 1000 = 999 THEN lpad('2', 19, '0')
                WHEN s.hx % 100 < 5 AND s.id >= 512 THEN lpad(((s.id / 512) * 512)::text, 19, '0') END,
            CASE WHEN st.state = 7 THEN 0 END,
            CASE WHEN s.hy % 100 < 2 THEN 'tenant-' || (s.hy / 100 % 300) END,
            b.batch,
            CASE WHEN s.hx % 10 < 4 THEN ARRAY['team:' || (s.hy % 4)] ELSE ARRAY[]::text[] END
                || CASE WHEN s.hy % 10 = 3 THEN ARRAY['customer:' || (s.hx / 10 % 5000)] ELSE ARRAY[]::text[] END
                || CASE WHEN s.hx % 50000 = 7 THEN ARRAY['rare:audit'] ELSE ARRAY[]::text[] END,
            CASE WHEN s.hy % 2 = 0 THEN 'flow-' || (s.id / 8) END
        FROM seed AS s
        CROSS JOIN LATERAL (SELECT CASE WHEN s.id % 1000 < 20 THEN (s.id / 1000) * 2 + (s.id % 2) + 1 END AS batch) AS b
        CROSS JOIN LATERAL (SELECT CASE
            WHEN b.batch IS NOT NULL AND s.id / 1000 % 4 = 0 THEN 1
            WHEN b.batch IS NOT NULL AND s.id / 1000 % 4 IN (1, 2) THEN 3
            WHEN b.batch IS NOT NULL THEN CASE WHEN s.hs % 2 = 0 THEN 3 ELSE 5 END
            WHEN s.hs < 6000 THEN 3 WHEN s.hs < 6500 THEN 5 WHEN s.hs < 6800 THEN 6 WHEN s.hs < 7800 THEN 1 WHEN s.hs < 8200 THEN 0
            WHEN s.hs < 8220 THEN 2 WHEN s.hs < 8420 THEN 4 WHEN s.hs < 8520 THEN 7 WHEN s.hs < 8550 THEN 8 ELSE 3 END AS state) AS st
        CROSS JOIN LATERAL (SELECT CASE WHEN s.hx % 250000 = 11 THEN 'rare-job' WHEN s.hn < 500 THEN 'send-email'
            WHEN s.hn < 800 THEN 'process-order' WHEN s.hn < 990 THEN 'task-' || (s.hn % 40) ELSE 'report-' || (s.hy % 200) END AS name) AS n
        CROSS JOIN LATERAL (SELECT CASE WHEN s.hy % 250000 = 13 THEN 'rare-queue' WHEN s.hq < 700 THEN 'default'
            WHEN s.hq < 900 THEN 'queue-' || (s.hq % 20) WHEN s.hq < 990 THEN 'bulk' ELSE 'q-' || lpad((s.hx % 150)::text, 3, '0') END AS queue) AS q
        ORDER BY s.id
        """,
        // Every job's creation; a claim for each job that ran; the move into its state for each that left the first.
        """
        INSERT INTO bellhop.job_transitions (id, job_id, from_state, to_state, at, node, reason, attempt)
        OVERRIDING SYSTEM VALUE
        SELECT j.id * 4, j.id, NULL, CASE WHEN j.state IN (0, 7) THEN j.state ELSE 1 END, j.created_at, 'seed', 0, NULL
        FROM bellhop.jobs AS j JOIN seed AS s ON s.id = j.id
        UNION ALL
        SELECT j.id * 4 + 1, j.id, 1, 2, j.created_at + interval '1 second', 'seed', 2, 1
        FROM bellhop.jobs AS j JOIN seed AS s ON s.id = j.id WHERE j.state IN (2, 3, 4, 5)
        UNION ALL
        SELECT j.id * 4 + 2, j.id, CASE WHEN j.state IN (6, 8) THEN 1 ELSE 2 END, j.state,
            least(j.created_at + interval '2 minutes', @anchor), 'seed',
            CASE j.state WHEN 3 THEN 3 WHEN 4 THEN 6 WHEN 5 THEN 7 WHEN 6 THEN 13 ELSE 4 END,
            CASE WHEN j.state IN (3, 4, 5) THEN 1 END
        FROM bellhop.jobs AS j JOIN seed AS s ON s.id = j.id WHERE j.state IN (3, 4, 5, 6, 8)
        """,
        """
        INSERT INTO bellhop.job_index (index_name, value, job_id, namespace)
        SELECT 'tag', t.tag, lpad(j.id::text, 19, '0'), j.namespace
        FROM bellhop.jobs AS j JOIN seed AS s ON s.id = j.id CROSS JOIN LATERAL unnest(j.tags) AS t(tag)
        UNION ALL
        SELECT 'correlation-id', j.correlation_id, lpad(j.id::text, 19, '0'), j.namespace
        FROM bellhop.jobs AS j JOIN seed AS s ON s.id = j.id WHERE j.correlation_id IS NOT NULL
        """,
        // Batch 2k + 1 holds the even members of ids 1000k to 1000k + 19, batch 2k + 2 the odd ones: open, succeeded,
        // succeeded or completed by k % 4.
        """
        INSERT INTO bellhop.batches (id, name, state, member_count, created_at, namespace)
        OVERRIDING SYSTEM VALUE
        SELECT b, 'batch-' || b, CASE (b - 1) / 2 % 4 WHEN 0 THEN 0 WHEN 3 THEN 2 ELSE 1 END, 10,
            @anchor - interval '30 days' + (((b - 1) / 2 * 1000)::float8 / @n) * interval '30 days', 'default'
        FROM generate_series(1, @n / 1000) AS g CROSS JOIN LATERAL (SELECT (g - 1) * 2 + 1 + @half AS b) AS x
        """,
        """
        INSERT INTO bellhop.job_log_lines (job_id, line_no, attempt, logged_at, level, category, message, property_keys, property_values, size)
        SELECT s.id, l, 1, s.created_at, 2, 'Seed', 'line ' || l, ARRAY[]::text[], ARRAY[]::text[], 20
        FROM seed AS s CROSS JOIN generate_series(1, 3) AS l WHERE s.hy % 100 = 50
        """,
        "DROP TABLE seed",
        // 10,000 node names, of which 100 have a heartbeat in the last 20 seconds and the rest stopped one to 90 days ago;
        // a tenth of a release before namespaces. 100 names are client-only nodes, with samples and no record.
        """
        INSERT INTO bellhop.nodes (node, names, recurring_jobs, last_heartbeat_at, namespace, stopped_at)
        SELECT 'node-' || lpad(k::text, 5, '0'), ARRAY['send-email'], '{}'::jsonb, beat.at,
            CASE WHEN k % 10 = 9 THEN NULL WHEN k % 10 IN (3, 6) THEN 'other' ELSE 'default' END,
            CASE WHEN NOT beat.recent THEN beat.at END
        FROM (SELECT g * 2 - @half AS k FROM generate_series(1, 5000) AS g) AS i
        CROSS JOIN LATERAL (SELECT k % 400 IN (37, 38, 43, 46) AS recent) AS r
        CROSS JOIN LATERAL (SELECT r.recent, CASE WHEN r.recent THEN @anchor - (k % 20) * interval '1 second'
            ELSE @anchor - interval '1 day' - (k % 89) * interval '1 day' - (k % 86400) * interval '1 second' END AS at) AS beat
        WHERE k % 400 NOT IN (101, 102, 103, 104)
        """,
        // A sample every 10 minutes: for 8 days of the running and client-only nodes, for 5.5 days up to 2 days ago of 50 gone.
        """
        INSERT INTO bellhop.node_samples (namespace, node, taken_at, cpu, working_set, gc_heap, thread_pool_queue, in_flight, concurrency,
            worker_utilisation)
        SELECT CASE WHEN k % 10 IN (3, 6) THEN 'other' ELSE 'default' END, 'node-' || lpad(k::text, 5, '0'),
            @anchor - CASE WHEN k % 400 IN (200, 201) THEN interval '2 days' ELSE interval '0 days' END - s * interval '10 minutes',
            0.25, 100000000, 50000000, 0, 1, 8, 0.1
        FROM (SELECT g * 2 - @half AS k FROM generate_series(1, 5000) AS g) AS i
        CROSS JOIN LATERAL generate_series(0, CASE WHEN k % 400 IN (200, 201) THEN 791 ELSE 1151 END) AS s
        WHERE k % 400 IN (37, 38, 43, 46, 101, 102, 103, 104, 200, 201)
        """,
        """
        INSERT INTO bellhop.recurring_jobs (name, origin, state, job_name, schedule, time_mode, misfire_policy, overlap_policy, orphan_policy,
            allow_runtime_override, payload, next_run_at, version, namespace)
        SELECT CASE WHEN k = 0 THEN 'recurring-busy' ELSE 'recurring-' || lpad(k::text, 5, '0') END, 1, CASE WHEN k % 10 = 9 THEN 1 ELSE 0 END,
            'send-email', '*/5 * * * *', 0, 0, 0, 0, false, '{}', @anchor + (k % 300) * interval '1 second', k + 1,
            CASE WHEN k % 4 = 3 THEN 'other' ELSE 'default' END
        FROM (SELECT g * 2 - @half AS k FROM generate_series(@half, 1000) AS g) AS i
        """,
        """
        INSERT INTO bellhop.recurring_occurrences (id, name, state, skip_reason, scheduled_for, job_id, namespace)
        OVERRIDING SYSTEM VALUE
        SELECT k * 100 + o, 'recurring-' || lpad(k::text, 5, '0'), CASE WHEN o % 6 = 0 THEN 2 ELSE 1 END, CASE WHEN o % 6 = 0 THEN 0 END,
            @anchor - (13 - o) * interval '1 hour', CASE WHEN o % 6 <> 0 THEN ((k * 7919 + o) % (@n / 2) + 1) * 2 - @half END,
            CASE WHEN k % 4 = 3 THEN 'other' ELSE 'default' END
        FROM (SELECT g * 2 - @half AS k FROM generate_series(1, 1000) AS g) AS i CROSS JOIN generate_series(1, 12) AS o
        UNION ALL
        SELECT 10000000 + k, 'recurring-busy', 1, NULL, @anchor - (20001 - k) * interval '5 minutes',
            ((k * 7919) % (@n / 2) + 1) * 2 - @half, 'default'
        FROM (SELECT g * 2 - @half AS k FROM generate_series(1, 10000) AS g) AS i
        """,
        """
        INSERT INTO bellhop.recurring_outcomes (name, kind, occurrence_id, scheduled_for, job_id, at, namespace)
        SELECT CASE WHEN k = 0 THEN 'recurring-busy' ELSE 'recurring-' || lpad(k::text, 5, '0') END, 0, k * 100 + 11,
            @anchor - interval '2 hours', ((k * 7919) % (@n / 2) + 1) * 2 - @half, @anchor - interval '2 hours',
            CASE WHEN k % 4 = 3 THEN 'other' ELSE 'default' END
        FROM (SELECT g * 2 - @half AS k FROM generate_series(@half, 1000) AS g) AS i
        """,
        """
        INSERT INTO bellhop.recurring_misses (id, name, first_missed, last_missed, missed_count, dropped_count, recorded_at, occurrence_ids,
            occurrence_states, occurrence_skip_reasons, occurrence_scheduled_for, occurrence_job_ids, namespace)
        OVERRIDING SYSTEM VALUE
        SELECT k, 'recurring-' || lpad((k % 2000 + 1)::text, 5, '0'), at, at, 1, 0, at, ARRAY[]::bigint[], ARRAY[]::integer[],
            ARRAY[]::integer[], ARRAY[]::timestamptz[], ARRAY[]::bigint[], CASE WHEN k % 4 = 3 THEN 'other' ELSE 'default' END
        FROM (SELECT g * 2 - @half AS k FROM generate_series(1, 2500) AS g) AS i
        CROSS JOIN LATERAL (SELECT @anchor - interval '60 days' + (k::float8 / 5000) * interval '60 days' AS at) AS t
        """,
        """
        INSERT INTO bellhop.launches (namespace, id, kind, job_name, job_id, launched_by, launched_at)
        OVERRIDING SYSTEM VALUE
        SELECT CASE WHEN k % 4 = 3 THEN 'other' ELSE 'default' END, k, 0, 'send-email', ((k * 7919) % (@n / 2) + 1) * 2 - @half,
            'operator', @anchor - (1001 - k) * interval '1 minute'
        FROM (SELECT g * 2 - @half AS k FROM generate_series(1, 500) AS g) AS i
        """,
        // 2% pending, 8% failed, 10% suppressed, the rest sent.
        """
        INSERT INTO bellhop.notification_deliveries (id, rule, subject, state, is_test, is_digest, attempts, created_at, updated_at, node,
            next_attempt_at)
        OVERRIDING SYSTEM VALUE
        SELECT k, 'rule-' || (k % 5), 'queue:default',
            CASE WHEN k % 100 < 2 THEN 0 WHEN k % 100 < 10 THEN 3 WHEN k % 100 < 20 THEN 2 ELSE 1 END, false, false, 1, at, at, 'seed', at
        FROM (SELECT g * 2 - @half AS k FROM generate_series(1, 20000) AS g) AS i
        CROSS JOIN LATERAL (SELECT @anchor - (40001 - k) * interval '1 minute' AS at) AS t
        """,
        // In each namespace, 600 keys of the dashboard at /jobs and 600 of one at /other; a few active ones are past expiry.
        """
        INSERT INTO bellhop.api_keys (namespace, name, key_hash, scope, created_by, dashboard, created_at, expires_at, state)
        SELECT ns, 'key-' || lpad(k::text, 4, '0') || CASE WHEN d = '/other' THEN '-other' ELSE '' END,
            md5(ns || d || k), k % 2, 'seed', d, @anchor - k * interval '1 minute',
            CASE WHEN k % 3 = 1 THEN @anchor + k * interval '1 hour'
                WHEN k % 3 = 2 AND (k % 10 >= 8 OR k % 150 = 2) THEN @anchor - k * interval '1 minute' END,
            CASE WHEN k % 10 = 9 THEN 1 WHEN k % 10 = 8 THEN 2 ELSE 0 END
        FROM (SELECT g * 2 - @half AS k FROM generate_series(1, 300) AS g) AS i
        CROSS JOIN (VALUES ('default'), ('other')) AS n(ns) CROSS JOIN (VALUES ('/jobs'), ('/other')) AS b(d)
        """,
        // Settings, which do not grow with use: written once.
        """
        INSERT INTO bellhop.queues (name, is_paused, concurrency_limit)
        SELECT 'queue-' || i, i % 5 = 0, CASE WHEN i % 3 = 0 THEN 4 END FROM generate_series(0, 14) AS i WHERE @half = 0
        UNION ALL
        SELECT 'idle-' || i, true, NULL FROM generate_series(0, 14) AS i WHERE @half = 0
        """,
        "INSERT INTO bellhop.throttles (key, concurrency_key_max) SELECT 'tenant-' || i, 1 + i % 5 FROM generate_series(0, 299) AS i WHERE @half = 0",
        // The notifications' lease, held for the day, and the five rules its holder published.
        "INSERT INTO bellhop.notification_lease (id, token, node, expires_at) SELECT 1, 'lease-seed', 'node-00001', @anchor + interval '1 day' WHERE @half = 0",
        "INSERT INTO bellhop.notification_rule_set (id, node, published_at) SELECT 1, 'node-00001', @anchor WHERE @half = 0",
        """
        INSERT INTO bellhop.notification_rules (name, trigger, channel, threshold, window_ticks, tolerance_ticks, template, cooldown_ticks, origin,
            overrides_configuration)
        SELECT 'rule-' || i, 0, 'ops', NULL, NULL, NULL, NULL, 0, 0, false FROM generate_series(0, 4) AS i WHERE @half = 0
        """,
    ];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Seeds half <paramref name="half"/> (0 or 1) of everything, as of <paramref name="anchor"/>.</summary>
    public static async Task SeedAsync(TestDatabase db, DateTimeOffset anchor, int half)
    {
        await using var connection = await db.OpenAsync();
        // The transitions, log lines and their foreign keys are written together and consistent, so the per-row key checks
        // are skipped where the user may, which halves the seed's time.
        if (await RunAsync<bool>(connection, "SELECT rolsuper FROM pg_roles WHERE rolname = current_user", anchor, half))
        {
            await RunAsync(connection, "SET session_replication_role = replica", anchor, half);
        }

        foreach (var statement in _statements)
        {
            await RunAsync(connection, statement, anchor, half);
        }

        await RunAsync(connection, "RESET session_replication_role", anchor, half);
        await RunAsync(connection, _sequences, anchor, half);
        await RunAsync(connection, "VACUUM (ANALYZE)", anchor, half);
        await RunAsync(connection, _noAutovacuum, anchor, half);
    }

    private static async Task RunAsync(NpgsqlConnection connection, string sql, DateTimeOffset anchor, int half)
    {
        await using var command = Command(connection, sql, anchor, half);
        await command.ExecuteNonQueryAsync(Ct);
    }

    private static async Task<T> RunAsync<T>(NpgsqlConnection connection, string sql, DateTimeOffset anchor, int half)
    {
        await using var command = Command(connection, sql, anchor, half);
        return (T)(await command.ExecuteScalarAsync(Ct))!;
    }

    private static NpgsqlCommand Command(NpgsqlConnection connection, string sql, DateTimeOffset anchor, int half)
    {
        // A statement of the seed can take tens of seconds on a loaded machine.
        var command = new NpgsqlCommand(sql, connection) { CommandTimeout = 600 };
        if (!sql.Contains('@', StringComparison.Ordinal))
        {
            return command;
        }

        command.Parameters.Add(new NpgsqlParameter("anchor", NpgsqlDbType.TimestampTz) { Value = anchor });
        command.Parameters.Add(new NpgsqlParameter("n", NpgsqlDbType.Integer) { Value = Jobs });
        command.Parameters.Add(new NpgsqlParameter("half", NpgsqlDbType.Integer) { Value = half });
        return command;
    }
}
