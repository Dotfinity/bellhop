using System.Data;
using Microsoft.Data.SqlClient;

namespace Bellhop.SqlServer.Tests.TestSupport;

/// <summary>
/// Fills the bellhop schema as a busy store of <see cref="Jobs"/> jobs looks after a month, in two halves of the same
/// shape: half 0 stores the even ids, half 1 the odd ones, so after the first the store holds half as many of everything
/// that grows with use, spread over the same 30 days, and ids still rise with creation time. The indexes of the large
/// tables are built after each half's rows are in, and the tables are rebuilt after the second, so both sizes are read
/// from pages as full as a store's own and with statistics of every row.
/// </summary>
/// <remarks>
/// Every value follows from the row's id through a fixed hash, so the seed is the same on every run: jobs in every state,
/// in two namespaces, of a few common names and many rare ones, in a few common queues and 150 small ones, some with a
/// parent (one parent with about a thousand children), a tag, a correlation id, a concurrency key, a captured log or a
/// batch; each with its transitions (created, claimed, finished), so retention has a backlog at the default retentions
/// and nothing at long ones. Besides jobs: node records, most of them stale and some of a release before namespaces, node
/// samples (of nodes with a record, of client-only nodes without one, and of nodes gone for days), recurring jobs with
/// occurrences and last outcomes (one with 20,000 occurrences), missed instants, launches, notification deliveries with
/// their lease and rules, the API keys of two dashboards, queue settings and throttle keys. The values are those of the PostgreSQL and SQLite
/// inventory seeds, so the three stores' numbers compare.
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

    // The tables whose indexes a half's rows would be written into one row at a time: they are disabled for the insert
    // and built after it from the sorted rows, which is several times faster.
    private const string _disableIndexes = """
        DECLARE @sql nvarchar(max) = N'';
        SELECT @sql += CONCAT(N'ALTER INDEX ', QUOTENAME(i.name), N' ON bellhop.', QUOTENAME(t.name), N' DISABLE;', NCHAR(10))
        FROM sys.indexes AS i JOIN sys.tables AS t ON t.object_id = i.object_id
        WHERE t.schema_id = SCHEMA_ID(N'bellhop') AND t.name IN (N'jobs', N'job_transitions', N'job_index') AND i.type = 2 AND i.is_disabled = 0;
        EXEC (@sql);
        """;

    // After the first half the tables were filled in key order, so only the disabled indexes are built; after the second,
    // whose rows went between the first's, every index of every table is rebuilt, so pages are as full at both sizes.
    private const string _buildIndexes = """
        DECLARE @sql nvarchar(max) = N'';
        IF @half = 0
            SELECT @sql += CONCAT(N'ALTER INDEX ', QUOTENAME(i.name), N' ON bellhop.', QUOTENAME(t.name), N' REBUILD;', NCHAR(10))
            FROM sys.indexes AS i JOIN sys.tables AS t ON t.object_id = i.object_id
            WHERE t.schema_id = SCHEMA_ID(N'bellhop') AND i.is_disabled = 1;
        ELSE
            SELECT @sql += CONCAT(N'ALTER INDEX ALL ON bellhop.', QUOTENAME(t.name), N' REBUILD;', NCHAR(10))
            FROM sys.tables AS t WHERE t.schema_id = SCHEMA_ID(N'bellhop');
        EXEC (@sql);
        UPDATE STATISTICS bellhop.jobs WITH COLUMNS;
        UPDATE STATISTICS bellhop.job_transitions WITH COLUMNS;
        UPDATE STATISTICS bellhop.job_index WITH COLUMNS;
        """;

    // The seed gives identities their values, which moves each identity past them; the sequence of claim order is moved here.
    private const string _sequences = """
        DECLARE @next bigint = (SELECT COALESCE(MAX(enqueue_order), 0) + 1 FROM bellhop.jobs);
        DECLARE @sql nvarchar(max) = CONCAT(N'ALTER SEQUENCE bellhop.enqueue_order RESTART WITH ', @next, N';');
        EXEC (@sql);
        """;

    private static readonly string[] _statements =
    [
        _disableIndexes,
        """
        CREATE TABLE #seed (id bigint NOT NULL PRIMARY KEY, ns nvarchar(32) NOT NULL, state int NOT NULL, batch bigint NULL,
            name nvarchar(200) NOT NULL, queue nvarchar(200) NOT NULL, hx bigint NOT NULL, hy bigint NOT NULL, created_at datetime2(7) NOT NULL,
            team nvarchar(256) NULL, customer nvarchar(256) NULL, rare nvarchar(256) NULL, correlation_id nvarchar(128) NULL)
        """,
        // Six hashes of each id: two rounds of multiplication modulo a prime with an xor-shift after each, in bigint
        // without overflow. States: 60% succeeded, 5% dead-lettered, 3% cancelled, 10% enqueued, 4% scheduled, 0.2%
        // processing, 2% failed, 1% awaiting, 0.3% unroutable, the rest succeeded. A batch's members are in the states its
        // own state allows, and in the default namespace.
        """
        WITH e AS (SELECT x FROM (VALUES (0), (1), (2), (3), (4), (5), (6), (7), (8), (9)) AS v(x)),
            g AS (SELECT a.x + 10 * b.x + 100 * c.x + 1000 * d.x + 10000 * f.x + 100000 * h.x + 1 AS g
                FROM e AS a CROSS JOIN e AS b CROSS JOIN e AS c CROSS JOIN e AS d CROSS JOIN e AS f CROSS JOIN e AS h),
            i AS (SELECT CAST(g AS bigint) * 2 - @half AS id FROM g WHERE g <= @n / 2),
            k AS (SELECT i.id, k.k FROM i CROSS JOIN (VALUES (1), (2), (3), (4), (5), (6)) AS k(k)),
            x1 AS (SELECT id, k, ((id * 8 + k) * CAST(2654435761 AS bigint) + 1013904223) % CAST(4294967291 AS bigint) AS x FROM k),
            x2 AS (SELECT id, k, x * 1597334677 % CAST(4294967279 AS bigint) AS x FROM x1),
            x3 AS (SELECT id, k, (x ^ (x / 131072)) % CAST(4294967291 AS bigint) * 1859775393 % CAST(4294967291 AS bigint) AS x FROM x2),
            hashed AS (SELECT id, k, x ^ (x / 65536) AS h FROM x3),
            s AS (
                SELECT id,
                    MAX(CASE WHEN k = 1 THEN h ELSE 0 END) % 10000 AS hs,
                    MAX(CASE WHEN k = 2 THEN h ELSE 0 END) % 5 AS hns,
                    MAX(CASE WHEN k = 3 THEN h ELSE 0 END) % 1000 AS hn,
                    MAX(CASE WHEN k = 4 THEN h ELSE 0 END) % 1000 AS hq,
                    MAX(CASE WHEN k = 5 THEN h ELSE 0 END) AS hx,
                    MAX(CASE WHEN k = 6 THEN h ELSE 0 END) AS hy
                FROM hashed GROUP BY id)
        INSERT INTO #seed WITH (TABLOCK) (id, ns, state, batch, name, queue, hx, hy, created_at, team, customer, rare, correlation_id)
        SELECT s.id, CASE WHEN b.batch IS NOT NULL OR s.hns <> 4 THEN N'default' ELSE N'other' END, st.state, b.batch, n.name, q.queue, s.hx, s.hy,
            DATEADD(second, CAST(s.id * 2592000.0 / @n AS int), DATEADD(day, -30, @anchor)),
            CASE WHEN s.hx % 10 < 4 THEN CONCAT(N'team:', s.hy % 4) END,
            CASE WHEN s.hy % 10 = 3 THEN CONCAT(N'customer:', s.hx / 10 % 5000) END,
            CASE WHEN s.hx % 50000 = 7 THEN N'rare:audit' END,
            CASE WHEN s.hy % 2 = 0 THEN CONCAT(N'flow-', s.id / 8) END
        FROM s
        CROSS APPLY (SELECT CASE WHEN s.id % 1000 < 20 THEN (s.id / 1000) * 2 + (s.id % 2) + 1 END AS batch) AS b
        CROSS APPLY (SELECT CASE
            WHEN b.batch IS NOT NULL AND s.id / 1000 % 4 = 0 THEN 1
            WHEN b.batch IS NOT NULL AND s.id / 1000 % 4 IN (1, 2) THEN 3
            WHEN b.batch IS NOT NULL THEN CASE WHEN s.hs % 2 = 0 THEN 3 ELSE 5 END
            WHEN s.hs < 6000 THEN 3 WHEN s.hs < 6500 THEN 5 WHEN s.hs < 6800 THEN 6 WHEN s.hs < 7800 THEN 1 WHEN s.hs < 8200 THEN 0
            WHEN s.hs < 8220 THEN 2 WHEN s.hs < 8420 THEN 4 WHEN s.hs < 8520 THEN 7 WHEN s.hs < 8550 THEN 8 ELSE 3 END AS state) AS st
        CROSS APPLY (SELECT CASE WHEN s.hx % 250000 = 11 THEN N'rare-job' WHEN s.hn < 500 THEN N'send-email'
            WHEN s.hn < 800 THEN N'process-order' WHEN s.hn < 990 THEN CONCAT(N'task-', s.hn % 40) ELSE CONCAT(N'report-', s.hy % 200) END AS name) AS n
        CROSS APPLY (SELECT CASE WHEN s.hy % 250000 = 13 THEN N'rare-queue' WHEN s.hq < 700 THEN N'default'
            WHEN s.hq < 900 THEN CONCAT(N'queue-', s.hq % 20) WHEN s.hq < 990 THEN N'bulk'
            ELSE CONCAT(N'q-', RIGHT(CONCAT(N'00', s.hx % 150), 3)) END AS queue) AS q
        """,
        """
        SET IDENTITY_INSERT bellhop.jobs ON;
        INSERT INTO bellhop.jobs WITH (TABLOCK) (id, namespace, name, queue, priority, state, payload, created_at, scheduled_at, retry_at,
            enqueued_at, enqueue_order, attempt, max_attempts, retry_delay_ticks, timeout_ticks, lease_owner, lease_token, lease_expires_at,
            parent_id, continuation_condition, concurrency_key, batch_id, tags, correlation_id)
        SELECT s.id, s.ns, s.name, s.queue, 0, s.state, N'{}', s.created_at,
            CASE WHEN s.state = 0 THEN DATEADD(second, 3600 + s.hy % 86400, @anchor) END,
            CASE WHEN s.state = 4 THEN DATEADD(second, 600 + s.hy % 3600, @anchor) END,
            CASE WHEN s.state = 1 THEN s.created_at END,
            CASE WHEN s.state = 1 THEN s.id END,
            CASE WHEN s.state IN (2, 3, 4, 5) THEN 1 ELSE 0 END, 5, N'[]', 0,
            CASE WHEN s.state = 2 THEN N'worker-1' END,
            CASE WHEN s.state = 2 THEN CONCAT(N'lease-', s.id) END,
            CASE WHEN s.state = 2 THEN DATEADD(minute, 5, @anchor) END,
            CASE WHEN s.state = 7 THEN RIGHT(CONCAT(N'0000000000000000000', s.id - 2), 19)
                WHEN s.hx % 1000 = 999 THEN RIGHT(CONCAT(N'0000000000000000000', 2), 19)
                WHEN s.hx % 100 < 5 AND s.id >= 512 THEN RIGHT(CONCAT(N'0000000000000000000', (s.id / 512) * 512), 19) END,
            CASE WHEN s.state = 7 THEN 0 END,
            CASE WHEN s.hy % 100 < 2 THEN CONCAT(N'tenant-', s.hy / 100 % 300) END,
            s.batch,
            CONCAT(N'[', CONCAT_WS(N',', N'"' + s.team + N'"', N'"' + s.customer + N'"', N'"' + s.rare + N'"'), N']'),
            s.correlation_id
        FROM #seed AS s
        ORDER BY s.id;
        SET IDENTITY_INSERT bellhop.jobs OFF;
        """,
        // Every job's creation; a claim for each job that ran; the move into its state for each that left the first.
        """
        SET IDENTITY_INSERT bellhop.job_transitions ON;
        INSERT INTO bellhop.job_transitions WITH (TABLOCK) (id, job_id, from_state, to_state, at, node, reason, attempt)
        SELECT s.id * 4 + t.k, s.id,
            CASE t.k WHEN 0 THEN NULL WHEN 1 THEN 1 ELSE CASE WHEN s.state IN (6, 8) THEN 1 ELSE 2 END END,
            CASE t.k WHEN 0 THEN CASE WHEN s.state IN (0, 7) THEN s.state ELSE 1 END WHEN 1 THEN 2 ELSE s.state END,
            CASE t.k WHEN 0 THEN s.created_at WHEN 1 THEN DATEADD(second, 1, s.created_at)
                ELSE CASE WHEN DATEADD(minute, 2, s.created_at) < @anchor THEN DATEADD(minute, 2, s.created_at) ELSE @anchor END END,
            N'seed',
            CASE t.k WHEN 0 THEN 0 WHEN 1 THEN 2 ELSE CASE s.state WHEN 3 THEN 3 WHEN 4 THEN 6 WHEN 5 THEN 7 WHEN 6 THEN 13 ELSE 4 END END,
            CASE WHEN t.k = 1 OR (t.k = 2 AND s.state IN (3, 4, 5)) THEN 1 END
        FROM #seed AS s
        JOIN (VALUES (0), (1), (2)) AS t(k)
            ON t.k = 0 OR (t.k = 1 AND s.state IN (2, 3, 4, 5)) OR (t.k = 2 AND s.state IN (3, 4, 5, 6, 8))
        ORDER BY 1;
        SET IDENTITY_INSERT bellhop.job_transitions OFF;
        """,
        """
        INSERT INTO bellhop.job_index WITH (TABLOCK) (index_name, value, job_id, namespace)
        SELECT v.index_name, v.value, RIGHT(CONCAT(N'0000000000000000000', s.id), 19), s.ns
        FROM #seed AS s
        CROSS APPLY (VALUES (N'tag', s.team), (N'tag', s.customer), (N'tag', s.rare), (N'correlationId', s.correlation_id)) AS v(index_name, value)
        WHERE v.value IS NOT NULL
        """,
        // Batch 2k + 1 holds the even members of ids 1000k to 1000k + 19, batch 2k + 2 the odd ones: open, succeeded,
        // succeeded or completed by k % 4.
        """
        SET IDENTITY_INSERT bellhop.batches ON;
        WITH g AS (SELECT DISTINCT batch FROM #seed WHERE batch IS NOT NULL)
        INSERT INTO bellhop.batches (id, name, state, member_count, created_at, namespace)
        SELECT g.batch, CONCAT(N'batch-', g.batch), CASE (g.batch - 1) / 2 % 4 WHEN 0 THEN 0 WHEN 3 THEN 2 ELSE 1 END, 10,
            DATEADD(second, CAST((g.batch - 1) / 2 * 1000 * 2592000.0 / @n AS int), DATEADD(day, -30, @anchor)), N'default'
        FROM g;
        SET IDENTITY_INSERT bellhop.batches OFF;
        """,
        """
        INSERT INTO bellhop.job_log_lines (job_id, line_no, attempt, logged_at, level, category, message, property_keys, property_values, size)
        SELECT s.id, l.l, 1, s.created_at, 2, N'Seed', CONCAT(N'line ', l.l), N'[]', N'[]', 20
        FROM #seed AS s CROSS JOIN (VALUES (1), (2), (3)) AS l(l) WHERE s.hy % 100 = 50
        """,
        "DROP TABLE #seed",
        // 10,000 node names, of which 100 have a heartbeat in the last 20 seconds and the rest stopped one to 90 days ago;
        // a tenth of a release before namespaces. 100 names are client-only nodes, with samples and no record.
        """
        WITH e AS (SELECT x FROM (VALUES (0), (1), (2), (3), (4), (5), (6), (7), (8), (9)) AS v(x)),
            i AS (SELECT (a.x + 10 * b.x + 100 * c.x + 1000 * d.x + 1) * 2 - @half AS k
                FROM e AS a CROSS JOIN e AS b CROSS JOIN e AS c CROSS JOIN e AS d WHERE a.x + 10 * b.x + 100 * c.x + 1000 * d.x < 5000)
        INSERT INTO bellhop.nodes (node, names, recurring_jobs, last_heartbeat_at, namespace, stopped_at)
        SELECT CONCAT(N'node-', RIGHT(CONCAT(N'0000', i.k), 5)), N'["send-email"]', N'{}', beat.at,
            CASE WHEN i.k % 10 = 9 THEN NULL WHEN i.k % 10 IN (3, 6) THEN N'other' ELSE N'default' END,
            CASE WHEN r.recent = 0 THEN beat.at END
        FROM i
        CROSS APPLY (SELECT CASE WHEN i.k % 400 IN (37, 38, 43, 46) THEN 1 ELSE 0 END AS recent) AS r
        CROSS APPLY (SELECT CASE WHEN r.recent = 1 THEN DATEADD(second, -(i.k % 20), @anchor)
            ELSE DATEADD(second, -(i.k % 86400), DATEADD(day, -1 - i.k % 89, @anchor)) END AS at) AS beat
        WHERE i.k % 400 NOT IN (101, 102, 103, 104)
        """,
        // A sample every 10 minutes: for 8 days of the running and client-only nodes, for 5.5 days up to 2 days ago of 50 gone.
        """
        WITH e AS (SELECT x FROM (VALUES (0), (1), (2), (3), (4), (5), (6), (7), (8), (9)) AS v(x)),
            i AS (SELECT (a.x + 10 * b.x + 100 * c.x + 1000 * d.x + 1) * 2 - @half AS k
                FROM e AS a CROSS JOIN e AS b CROSS JOIN e AS c CROSS JOIN e AS d WHERE a.x + 10 * b.x + 100 * c.x + 1000 * d.x < 5000),
            s AS (SELECT a.x + 10 * b.x + 100 * c.x + 1000 * d.x AS s FROM e AS a CROSS JOIN e AS b CROSS JOIN e AS c CROSS JOIN e AS d)
        INSERT INTO bellhop.node_samples (namespace, node, taken_at, cpu, working_set, gc_heap, thread_pool_queue, in_flight, concurrency,
            worker_utilisation)
        SELECT CASE WHEN i.k % 10 IN (3, 6) THEN N'other' ELSE N'default' END, CONCAT(N'node-', RIGHT(CONCAT(N'0000', i.k), 5)),
            DATEADD(minute, -10 * s.s, DATEADD(day, CASE WHEN i.k % 400 IN (200, 201) THEN -2 ELSE 0 END, @anchor)),
            0.25, 100000000, 50000000, 0, 1, 8, 0.1
        FROM i JOIN s ON s.s <= CASE WHEN i.k % 400 IN (200, 201) THEN 791 ELSE 1151 END
        WHERE i.k % 400 IN (37, 38, 43, 46, 101, 102, 103, 104, 200, 201)
        """,
        """
        WITH e AS (SELECT x FROM (VALUES (0), (1), (2), (3), (4), (5), (6), (7), (8), (9)) AS v(x)),
            i AS (SELECT (a.x + 10 * b.x + 100 * c.x + 1000 * d.x) * 2 - @half AS k
                FROM e AS a CROSS JOIN e AS b CROSS JOIN e AS c CROSS JOIN e AS d WHERE a.x + 10 * b.x + 100 * c.x + 1000 * d.x BETWEEN @half AND 1000)
        INSERT INTO bellhop.recurring_jobs (name, origin, state, job_name, schedule, time_mode, misfire_policy, overlap_policy, orphan_policy,
            allow_runtime_override, payload, next_run_at, version, namespace)
        SELECT CASE WHEN i.k = 0 THEN N'recurring-busy' ELSE CONCAT(N'recurring-', RIGHT(CONCAT(N'0000', i.k), 5)) END, 1,
            CASE WHEN i.k % 10 = 9 THEN 1 ELSE 0 END, N'send-email', N'*/5 * * * *', 0, 0, 0, 0, 0, N'{}', DATEADD(second, i.k % 300, @anchor),
            i.k + 1, CASE WHEN i.k % 4 = 3 THEN N'other' ELSE N'default' END
        FROM i
        """,
        """
        SET IDENTITY_INSERT bellhop.recurring_occurrences ON;
        WITH e AS (SELECT x FROM (VALUES (0), (1), (2), (3), (4), (5), (6), (7), (8), (9)) AS v(x)),
            n AS (SELECT a.x + 10 * b.x + 100 * c.x + 1000 * d.x + 1 AS g FROM e AS a CROSS JOIN e AS b CROSS JOIN e AS c CROSS JOIN e AS d),
            i AS (SELECT CAST(g AS bigint) * 2 - @half AS k FROM n WHERE g <= 1000),
            busy AS (SELECT CAST(g AS bigint) * 2 - @half AS k FROM n WHERE g <= 10000)
        INSERT INTO bellhop.recurring_occurrences (id, name, state, skip_reason, scheduled_for, job_id, namespace)
        SELECT i.k * 100 + o.o, CONCAT(N'recurring-', RIGHT(CONCAT(N'0000', i.k), 5)), CASE WHEN o.o % 6 = 0 THEN 2 ELSE 1 END,
            CASE WHEN o.o % 6 = 0 THEN 0 END, DATEADD(hour, o.o - 13, @anchor),
            CASE WHEN o.o % 6 <> 0 THEN ((i.k * 7919 + o.o) % (@n / 2) + 1) * 2 - @half END,
            CASE WHEN i.k % 4 = 3 THEN N'other' ELSE N'default' END
        FROM i CROSS JOIN (VALUES (1), (2), (3), (4), (5), (6), (7), (8), (9), (10), (11), (12)) AS o(o)
        UNION ALL
        SELECT 10000000 + busy.k, N'recurring-busy', 1, NULL, DATEADD(minute, -5 * (20001 - busy.k), @anchor),
            ((busy.k * 7919) % (@n / 2) + 1) * 2 - @half, N'default'
        FROM busy;
        SET IDENTITY_INSERT bellhop.recurring_occurrences OFF;
        """,
        """
        WITH e AS (SELECT x FROM (VALUES (0), (1), (2), (3), (4), (5), (6), (7), (8), (9)) AS v(x)),
            i AS (SELECT CAST(a.x + 10 * b.x + 100 * c.x + 1000 * d.x AS bigint) * 2 - @half AS k
                FROM e AS a CROSS JOIN e AS b CROSS JOIN e AS c CROSS JOIN e AS d WHERE a.x + 10 * b.x + 100 * c.x + 1000 * d.x BETWEEN @half AND 1000)
        INSERT INTO bellhop.recurring_outcomes (name, kind, occurrence_id, scheduled_for, job_id, at, namespace)
        SELECT CASE WHEN i.k = 0 THEN N'recurring-busy' ELSE CONCAT(N'recurring-', RIGHT(CONCAT(N'0000', i.k), 5)) END, 0, i.k * 100 + 11,
            DATEADD(hour, -2, @anchor), ((i.k * 7919) % (@n / 2) + 1) * 2 - @half, DATEADD(hour, -2, @anchor),
            CASE WHEN i.k % 4 = 3 THEN N'other' ELSE N'default' END
        FROM i
        """,
        """
        SET IDENTITY_INSERT bellhop.recurring_misses ON;
        WITH e AS (SELECT x FROM (VALUES (0), (1), (2), (3), (4), (5), (6), (7), (8), (9)) AS v(x)),
            i AS (SELECT CAST(a.x + 10 * b.x + 100 * c.x + 1000 * d.x + 1 AS bigint) * 2 - @half AS k
                FROM e AS a CROSS JOIN e AS b CROSS JOIN e AS c CROSS JOIN e AS d WHERE a.x + 10 * b.x + 100 * c.x + 1000 * d.x < 2500)
        INSERT INTO bellhop.recurring_misses (id, name, first_missed, last_missed, missed_count, dropped_count, recorded_at, occurrence_ids,
            occurrence_states, occurrence_skip_reasons, occurrence_scheduled_for, occurrence_job_ids, namespace)
        SELECT i.k, CONCAT(N'recurring-', RIGHT(CONCAT(N'0000', i.k % 2000 + 1), 5)), t.at, t.at, 1, 0, t.at, N'[]', N'[]', N'[]', N'[]', N'[]',
            CASE WHEN i.k % 4 = 3 THEN N'other' ELSE N'default' END
        FROM i CROSS APPLY (SELECT DATEADD(second, CAST(i.k * 5184000.0 / 5000 AS int), DATEADD(day, -60, @anchor)) AS at) AS t;
        SET IDENTITY_INSERT bellhop.recurring_misses OFF;
        """,
        """
        SET IDENTITY_INSERT bellhop.launches ON;
        WITH e AS (SELECT x FROM (VALUES (0), (1), (2), (3), (4), (5), (6), (7), (8), (9)) AS v(x)),
            i AS (SELECT CAST(a.x + 10 * b.x + 100 * c.x + 1 AS bigint) * 2 - @half AS k
                FROM e AS a CROSS JOIN e AS b CROSS JOIN e AS c WHERE a.x + 10 * b.x + 100 * c.x < 500)
        INSERT INTO bellhop.launches (namespace, id, kind, job_name, job_id, launched_by, launched_at)
        SELECT CASE WHEN i.k % 4 = 3 THEN N'other' ELSE N'default' END, i.k, 0, N'send-email', ((i.k * 7919) % (@n / 2) + 1) * 2 - @half,
            N'operator', DATEADD(minute, -(1001 - i.k), @anchor)
        FROM i;
        SET IDENTITY_INSERT bellhop.launches OFF;
        """,
        // 2% pending, 8% failed, 10% suppressed, the rest sent.
        """
        SET IDENTITY_INSERT bellhop.notification_deliveries ON;
        WITH e AS (SELECT x FROM (VALUES (0), (1), (2), (3), (4), (5), (6), (7), (8), (9)) AS v(x)),
            i AS (SELECT CAST(a.x + 10 * b.x + 100 * c.x + 1000 * d.x + 10000 * f.x + 1 AS bigint) * 2 - @half AS k
                FROM e AS a CROSS JOIN e AS b CROSS JOIN e AS c CROSS JOIN e AS d CROSS JOIN e AS f
                WHERE a.x + 10 * b.x + 100 * c.x + 1000 * d.x + 10000 * f.x < 20000)
        INSERT INTO bellhop.notification_deliveries (id, [rule], subject, state, is_test, is_digest, attempts, created_at, updated_at, node,
            next_attempt_at)
        SELECT i.k, CONCAT(N'rule-', i.k % 5), N'queue:default',
            CASE WHEN i.k % 100 < 2 THEN 0 WHEN i.k % 100 < 10 THEN 3 WHEN i.k % 100 < 20 THEN 2 ELSE 1 END, 0, 0, 1, t.at, t.at, N'seed', t.at
        FROM i CROSS APPLY (SELECT DATEADD(minute, -(40001 - i.k), @anchor) AS at) AS t;
        SET IDENTITY_INSERT bellhop.notification_deliveries OFF;
        """,
        // In each namespace, 600 keys of the dashboard at /jobs and 600 of one at /other; a few active ones are past expiry.
        """
        WITH e AS (SELECT x FROM (VALUES (0), (1), (2), (3), (4), (5), (6), (7), (8), (9)) AS v(x)),
            i AS (SELECT (a.x + 10 * b.x + 100 * c.x + 1) * 2 - @half AS k FROM e AS a CROSS JOIN e AS b CROSS JOIN e AS c WHERE a.x + 10 * b.x + 100 * c.x < 300)
        INSERT INTO bellhop.api_keys (namespace, name, key_hash, scope, created_by, dashboard, created_at, expires_at, state)
        SELECT n.ns, CONCAT(N'key-', RIGHT(CONCAT(N'000', i.k), 4), CASE WHEN d.d = N'/other' THEN N'-other' ELSE N'' END),
            LOWER(CONVERT(nvarchar(64), HASHBYTES('MD5', CONCAT(n.ns, d.d, i.k)), 2)), i.k % 2, N'seed', d.d, DATEADD(minute, -i.k, @anchor),
            CASE WHEN i.k % 3 = 1 THEN DATEADD(hour, i.k, @anchor)
                WHEN i.k % 3 = 2 AND (i.k % 10 >= 8 OR i.k % 150 = 2) THEN DATEADD(minute, -i.k, @anchor) END,
            CASE WHEN i.k % 10 = 9 THEN 1 WHEN i.k % 10 = 8 THEN 2 ELSE 0 END
        FROM i CROSS JOIN (VALUES (N'default'), (N'other')) AS n(ns) CROSS JOIN (VALUES (N'/jobs'), (N'/other')) AS d(d)
        """,
        // Settings, which do not grow with use: written once.
        """
        WITH i AS (SELECT x FROM (VALUES (0), (1), (2), (3), (4), (5), (6), (7), (8), (9), (10), (11), (12), (13), (14)) AS v(x))
        INSERT INTO bellhop.queues (name, is_paused, concurrency_limit)
        SELECT CONCAT(N'queue-', x), CASE WHEN x % 5 = 0 THEN 1 ELSE 0 END, CASE WHEN x % 3 = 0 THEN 4 END FROM i WHERE @half = 0
        UNION ALL
        SELECT CONCAT(N'idle-', x), 1, NULL FROM i WHERE @half = 0
        """,
        """
        WITH e AS (SELECT x FROM (VALUES (0), (1), (2), (3), (4), (5), (6), (7), (8), (9)) AS v(x))
        INSERT INTO bellhop.throttles ([key], concurrency_key_max)
        SELECT CONCAT(N'tenant-', a.x + 10 * b.x + 100 * c.x), 1 + (a.x + 10 * b.x + 100 * c.x) % 5
        FROM e AS a CROSS JOIN e AS b CROSS JOIN e AS c WHERE a.x + 10 * b.x + 100 * c.x < 300 AND @half = 0
        """,
        // The notifications' lease, held for the day, and the five rules its holder published.
        """
        INSERT INTO bellhop.notification_lease (id, token, node, expires_at) SELECT 1, N'lease-seed', N'node-00001', DATEADD(day, 1, @anchor) WHERE @half = 0;
        INSERT INTO bellhop.notification_rule_set (id, node, published_at) SELECT 1, N'node-00001', @anchor WHERE @half = 0;
        INSERT INTO bellhop.notification_rules (name, [trigger], channel, threshold, window_ticks, tolerance_ticks, template, cooldown_ticks,
            origin, overrides_configuration)
        SELECT CONCAT(N'rule-', x), 0, N'ops', NULL, NULL, NULL, NULL, 0, 0, 0
        FROM (VALUES (0), (1), (2), (3), (4)) AS v(x) WHERE @half = 0
        """,
        _buildIndexes,
        _sequences,
    ];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Seeds half <paramref name="half"/> (0 or 1) of everything, as of <paramref name="anchor"/>.</summary>
    public static async Task SeedAsync(TestDatabase db, DateTimeOffset anchor, int half)
    {
        await using var connection = await db.OpenAsync();
        foreach (var statement in _statements)
        {
            // A statement of the seed can take tens of seconds on a loaded machine. One with parameters runs in a scope of
            // its own (sp_executesql), so the statement that creates the seed's temporary table has none: the table is the
            // session's and outlives it.
            await using var command = new SqlCommand(statement, connection) { CommandTimeout = 600 };
            if (!statement.Contains('@', StringComparison.Ordinal))
            {
                await command.ExecuteNonQueryAsync(Ct);
                continue;
            }

            command.Parameters.Add(new SqlParameter("@anchor", SqlDbType.DateTime2) { Scale = 7, Value = anchor.UtcDateTime });
            command.Parameters.Add(new SqlParameter("@n", SqlDbType.Int) { Value = Jobs });
            command.Parameters.Add(new SqlParameter("@half", SqlDbType.Int) { Value = half });
            await command.ExecuteNonQueryAsync(Ct);
        }
    }
}
