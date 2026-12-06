using System.Collections.Concurrent;
using System.Globalization;
using Bellhop.Hosting;
using Bellhop.Jobs;
using Bellhop.Notifications;
using Bellhop.PostgreSql.Schema;
using Bellhop.Scheduling;
using Bellhop.Storage;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using NpgsqlTypes;

namespace Bellhop.PostgreSql.Storage;

/// <summary>
/// The PostgreSQL store's evaluation of one notification rule, inside the transaction of
/// <see cref="PostgreSqlAlertsStore.EvaluateRuleAsync"/>, which has locked the lease row FOR UPDATE. It reads every
/// namespace: the alerts are the whole store's.
/// </summary>
/// <remarks>
/// <para>
/// Identity ids are drawn at insert and commit out of order, so a position on ids alone could pass a row that commits
/// later. Events are positioned by (xact, id) instead, xact being the inserting transaction's id, and only rows whose
/// transaction is below the snapshot's xmin are read: every such transaction has ended, so no row can appear behind a
/// position once it was passed. The horizon and the rows are read in one statement, so from one snapshot. An open write
/// transaction anywhere on the server holds the horizon back, which delays the events after it until it ends, and never
/// loses one. txid_current() and txid_snapshot_xmin() are used, not their PostgreSQL 13 successors, which 12 lacks.
/// </para>
/// <para>
/// Failure rates are counted from the transitions by primary key, after the last one counted, into cumulative counts
/// per job name and minute. A window is counted in whole minutes, so its start may be up to a minute late, and a
/// transition that commits after a higher id was counted is never counted: a rate, unlike an event, may miss one.
/// </para>
/// </remarks>
internal sealed class PostgreSqlRuleEvaluator
{
    // A failure-rate evaluation counts at most this many pages of transitions; the rest wait for the next one.
    private const int _ratePageSize = 10_000;
    private const int _maxRatePages = 3;

    // The most counts per job name one evaluation drops: a minute's row each minute is all the steady state adds.
    private const int _ratePrunePerName = 100;

    // The counts per minute a window can reach back to; older ones are dropped but the latest of them, a window's start.
    private static readonly long _keptRateMicroseconds = NotificationRule.MaxDuration.Ticks / TimeSpan.TicksPerMicrosecond;

    private readonly Func<NpgsqlConnection, NpgsqlTransaction, string, NotificationFiring, CancellationToken, Task<NotificationDelivery>> _decide;
    private readonly string _getVersion;
    private readonly string _startVersion;
    private readonly string _saveVersion;
    private readonly string _deadLetters;
    private readonly string _failedAttempts;
    private readonly string _misses;
    private readonly string _occurrenceStarts;
    private readonly string _lostNodes;
    private readonly string _getMarks;
    private readonly string _insertMarks;
    private readonly string _startRates;
    private readonly string _countRates;
    private readonly string _pruneRates;
    private readonly string _failingNames;
    private readonly string _deepQueues;
    private readonly string _starvedKeys;
    private readonly string _lateRecurringJobs;
    private readonly string _schema;
    private readonly ILogger _logger;

    // The versions whose positions this process found ahead of the server's transactions, each logged once.
    private readonly ConcurrentDictionary<long, bool> _positionsAhead = new();

    // 1 while the failure-rate counts lag the transitions, so falling behind and catching up are each logged once.
    private int _ratesBehind;

    /// <param name="schema">The store's schema.</param>
    /// <param name="decide">
    /// Creates a firing's delivery in the evaluation's transaction, Pending or Suppressed as the cooldowns and cap decide.
    /// </param>
    /// <param name="logger">The store's logger; none when null.</param>
    public PostgreSqlRuleEvaluator(
        string schema,
        Func<NpgsqlConnection, NpgsqlTransaction, string, NotificationFiring, CancellationToken, Task<NotificationDelivery>> decide,
        ILogger? logger = null)
    {
        _decide = decide;
        _schema = schema;
        _logger = logger ?? NullLogger.Instance;
        var s = SchemaName.Quote(schema);
        var enqueued = StoreSql.Number(JobState.Enqueued);
        var processing = StoreSql.Number(JobState.Processing);
        var failedReasons = string.Join(", ", NotificationEvaluation.FailedAttemptReasons.Order().Select(static reason => StoreSql.Number(reason)));
        const string Horizon = "txid_snapshot_xmin(txid_current_snapshot())";

        // A threshold or tolerance the trigger does not read is stored as 'NaN' or -1, so the unique constraint compares
        // every version as values.
        const string VersionKey = "rule = @rule AND trigger = @trigger AND threshold = @threshold AND tolerance_ticks = @tolerance_ticks";

        _getVersion = $"""
            SELECT id, events_xact, events_id, starts_xact, starts_id, nodes_at, nodes_node
            FROM {s}.notification_rule_versions
            WHERE {VersionKey}
            """;

        // The version starts at the store's present: every row below the horizon, and every node lost by now, is before it.
        _startVersion = $"""
            INSERT INTO {s}.notification_rule_versions (rule, trigger, threshold, tolerance_ticks, started_at, events_xact, events_id,
                starts_xact, starts_id, nodes_at, nodes_node)
            SELECT @rule, @trigger, @threshold, @tolerance_ticks, now(), h.xmin, 0, h.xmin, 0,
                now() - @lost_after_us * interval '1 microsecond', NULL
            FROM (SELECT {Horizon} AS xmin) AS h
            ON CONFLICT (rule, trigger, threshold, tolerance_ticks) DO NOTHING
            """;

        _saveVersion = $"""
            UPDATE {s}.notification_rule_versions
            SET events_xact = @events_xact, events_id = @events_id, starts_xact = @starts_xact, starts_id = @starts_id,
                nodes_at = @nodes_at, nodes_node = @nodes_node
            WHERE id = @id
            """;

        // One row for the horizon, then one per event, oldest first; an empty page leaves the event columns null.
        string Events(string page) => $"""
            WITH horizon AS MATERIALIZED (SELECT {Horizon} AS xmin)
            SELECT h.xmin, e.xact, e.id, e.key_id, e.subject, e.fires
            FROM horizon AS h
            LEFT JOIN LATERAL ({page}) AS e ON true
            ORDER BY e.xact, e.id
            """;

        // The literals match the partial indexes' predicates, which the planner needs to use them.
        _deadLetters = Events($"""
            SELECT t.xact, t.id, t.id AS key_id, lpad(t.job_id::text, 19, '0') AS subject, true AS fires
            FROM {s}.job_transitions AS t
            WHERE t.to_state = {StoreSql.Number(JobState.DeadLettered)} AND t.xact IS NOT NULL
                AND (t.xact, t.id) > (@after_xact, @after_id) AND t.xact < h.xmin
            ORDER BY t.xact, t.id
            LIMIT @max_count
            """);

        _failedAttempts = Events($"""
            SELECT t.xact, t.id, t.id AS key_id, lpad(t.job_id::text, 19, '0') AS subject, true AS fires
            FROM {s}.job_transitions AS t
            WHERE t.reason IN ({failedReasons}) AND t.xact IS NOT NULL AND t.attempt = @attempt
                AND (t.xact, t.id) > (@after_xact, @after_id) AND t.xact < h.xmin
            ORDER BY t.xact, t.id
            LIMIT @max_count
            """);

        _misses = Events($"""
            SELECT m.xact, m.id, m.id AS key_id, m.name AS subject, true AS fires
            FROM {s}.recurring_misses AS m
            WHERE m.xact IS NOT NULL AND (m.xact, m.id) > (@after_xact, @after_id) AND m.xact < h.xmin
            ORDER BY m.xact, m.id
            LIMIT @max_count
            """);

        // A job whose occurrence is no longer stored cannot be judged late, and fires nothing.
        _occurrenceStarts = Events($"""
            SELECT j.xact, j.id, o.id AS key_id, o.name AS subject,
                coalesce(j.created_at > o.scheduled_for + @tolerance_us * interval '1 microsecond', false) AS fires
            FROM {s}.jobs AS j
            LEFT JOIN {s}.recurring_occurrences AS o ON o.id = j.occurrence_id
            WHERE j.occurrence_id IS NOT NULL AND j.xact IS NOT NULL
                AND (j.xact, j.id) > (@after_xact, @after_id) AND j.xact < h.xmin
            ORDER BY j.xact, j.id
            LIMIT @max_count
            """);

        // A null @after_node reads no node at @after_at: every one there was read.
        _lostNodes = $"""
            WITH bound AS MATERIALIZED (SELECT now() - @lost_after_us * interval '1 microsecond' AS lost_at)
            SELECT b.lost_at, n.node, n.last_heartbeat_at
            FROM bound AS b
            LEFT JOIN LATERAL (
                SELECT x.node, x.last_heartbeat_at
                FROM {s}.nodes AS x
                WHERE x.stopped_at IS NULL AND x.last_heartbeat_at <= b.lost_at AND x.last_heartbeat_at >= @after_at
                    AND (x.last_heartbeat_at > @after_at OR x.node > @after_node)
                ORDER BY x.last_heartbeat_at, x.node
                LIMIT @max_count
            ) AS n ON true
            ORDER BY n.last_heartbeat_at, n.node
            """;

        _getMarks = $"SELECT event FROM {s}.notification_event_marks WHERE rule = @rule AND event = ANY (@events)";

        _insertMarks = $"""
            INSERT INTO {s}.notification_event_marks (rule, event, delivery_id)
            SELECT @rule, m.event, m.delivery_id FROM unnest(@events, @deliveries) AS m(event, delivery_id)
            """;

        _startRates = $"""
            INSERT INTO {s}.notification_rate_progress (singleton, last_transition)
            SELECT true, coalesce(max(t.id), 0) FROM {s}.job_transitions AS t
            ON CONFLICT DO NOTHING
            """;

        // One page of transitions after the last one counted, each given its job's name (a removed job's are skipped),
        // counted per name and minute in UTC. The name is a scalar subquery, one primary-key probe per ended attempt: as a
        // join, the planner hashes the whole of jobs for the page's estimated 10,000 rows. It is materialized, so the
        // probe runs once per row. A transition whose minute is before its name's latest counts
        // row is counted in that row, so the rows stay cumulative. Returns how many transitions the page held.
        _countRates = $"""
            WITH page AS MATERIALIZED (
                SELECT t.id, t.at, t.job_id, t.reason, t.from_state, t.to_state
                FROM {s}.job_transitions AS t
                WHERE t.id > (SELECT p.last_transition FROM {s}.notification_rate_progress AS p WHERE p.singleton)
                ORDER BY t.id
                LIMIT {_ratePageSize}
            ), ended AS MATERIALIZED (
                SELECT (SELECT j.name FROM {s}.jobs AS j WHERE j.id = g.job_id) AS name, g.at, g.reason
                FROM page AS g
                WHERE g.reason IN ({failedReasons}) OR (g.from_state = {processing} AND g.to_state = {StoreSql.Number(JobState.Succeeded)})
            ), counted AS (
                SELECT e.name, date_trunc('minute', e.at AT TIME ZONE 'UTC') AT TIME ZONE 'UTC' AS minute,
                    count(*) AS attempts, count(*) FILTER (WHERE e.reason IN ({failedReasons})) AS failures
                FROM ended AS e
                WHERE e.name IS NOT NULL
                GROUP BY e.name, 2
            ), placed AS (
                SELECT c.name, greatest(c.minute, t.minute) AS minute, sum(c.attempts) AS attempts, sum(c.failures) AS failures
                FROM counted AS c
                LEFT JOIN {s}.notification_rate_totals AS t ON t.name = c.name
                GROUP BY c.name, 2
            ), running AS (
                SELECT p.name, p.minute,
                    coalesce(t.attempts, 0) + sum(p.attempts) OVER w AS attempts,
                    coalesce(t.failures, 0) + sum(p.failures) OVER w AS failures
                FROM placed AS p
                LEFT JOIN {s}.notification_rate_totals AS t ON t.name = p.name
                WINDOW w AS (PARTITION BY p.name ORDER BY p.minute)
            ), counts AS (
                INSERT INTO {s}.notification_rate_counts (name, minute, attempts, failures)
                SELECT r.name, r.minute, r.attempts, r.failures FROM running AS r
                ON CONFLICT (name, minute) DO UPDATE SET attempts = excluded.attempts, failures = excluded.failures
            ), totals AS (
                INSERT INTO {s}.notification_rate_totals (name, attempts, failures, minute)
                SELECT DISTINCT ON (r.name) r.name, r.attempts, r.failures, r.minute FROM running AS r ORDER BY r.name, r.minute DESC
                ON CONFLICT (name) DO UPDATE SET attempts = excluded.attempts, failures = excluded.failures, minute = excluded.minute
            ), progressed AS (
                UPDATE {s}.notification_rate_progress
                SET last_transition = (SELECT max(g.id) FROM page AS g)
                WHERE singleton AND EXISTS (SELECT FROM page)
            )
            SELECT count(*)::integer FROM page
            """;

        // Per job name, one primary-key probe for the latest row older than the counts kept, and a range read of at most
        // RatePrunePerName rows below it, deleted by their row ids: a join of the delete to those rows is hashed over the
        // whole table. The rest go at the next evaluation; only this transaction, under the lease's lock, writes the counts.
        _pruneRates = $"""
            DELETE FROM {s}.notification_rate_counts AS k
            WHERE k.ctid = ANY (ARRAY(
                SELECT d.ctid
                FROM {s}.notification_rate_totals AS t
                CROSS JOIN LATERAL (
                    SELECT c.minute FROM {s}.notification_rate_counts AS c
                    WHERE c.name = t.name AND c.minute < now() - {_keptRateMicroseconds} * interval '1 microsecond'
                    ORDER BY c.minute DESC
                    LIMIT 1
                ) AS kept
                CROSS JOIN LATERAL (
                    SELECT c.ctid FROM {s}.notification_rate_counts AS c
                    WHERE c.name = t.name AND c.minute < kept.minute
                    ORDER BY c.minute
                    LIMIT {_ratePrunePerName}
                ) AS d))
            """;

        // The ended attempts in the window are the totals less the latest counts at or before its start.
        _failingNames = Condition(s, $"""
            candidates AS (
                SELECT t.name AS subject
                FROM {s}.notification_rate_totals AS t
                LEFT JOIN LATERAL (
                    SELECT k.attempts, k.failures
                    FROM {s}.notification_rate_counts AS k
                    WHERE k.name = t.name AND k.minute <= now() - @window_us * interval '1 microsecond'
                    ORDER BY k.minute DESC
                    LIMIT 1
                ) AS b ON true
                WHERE t.attempts > coalesce(b.attempts, 0)
                    AND (t.failures - coalesce(b.failures, 0))::double precision / (t.attempts - coalesce(b.attempts, 0)) > @threshold
            )
            """);

        // The queues with a waiting job, one index probe each, and of those the ones with a job past the threshold's
        // place, so a probe reads no more than the threshold's jobs, however deep the queue is.
        _deepQueues = Condition(s, $"""
            queues AS (
                SELECT (SELECT min(j.queue) FROM {s}.jobs AS j WHERE j.state = {enqueued}) AS queue
                UNION ALL
                SELECT (SELECT min(j.queue) FROM {s}.jobs AS j WHERE j.state = {enqueued} AND j.queue > q.queue)
                FROM queues AS q
                WHERE q.queue IS NOT NULL
            ), candidates AS (
                SELECT q.queue AS subject
                FROM queues AS q
                WHERE q.queue IS NOT NULL AND EXISTS (
                    SELECT FROM {s}.jobs AS d
                    WHERE d.state = {enqueued} AND d.queue = q.queue
                    ORDER BY d.priority DESC, d.enqueue_order
                    OFFSET @depth
                    LIMIT 1)
            )
            """);

        // A key is at its limit as a claim judges it, and one of the jobs it holds back, in a queue that is not paused, has
        // waited longer than the tolerance since it last entered Enqueued.
        string Waiting(string keyColumn, string key) => $"""
            EXISTS (
                SELECT FROM {s}.jobs AS w
                LEFT JOIN {s}.queues AS q ON q.name = w.queue
                WHERE w.state = {enqueued} AND w.{keyColumn} = {key}
                    AND w.enqueued_at < now() - @tolerance_us * interval '1 microsecond' AND NOT coalesce(q.is_paused, false))
            """;
        _starvedKeys = Condition(s, $"""
            {StoreSql.ThrottleClock}, full_keys AS MATERIALIZED (
                SELECT p.concurrency_key AS key
                FROM {s}.jobs AS p
                LEFT JOIN {s}.throttles AS t ON t.key = p.concurrency_key
                WHERE p.state = {processing} AND p.concurrency_key IS NOT NULL
                GROUP BY p.concurrency_key, t.concurrency_key_max
                HAVING {StoreSql.KeyFull("count(*)", "t")}
            ), exhausted_keys AS MATERIALIZED (
                SELECT t.key
                FROM {s}.throttles AS t, clock
                WHERE {StoreSql.RateExhausted(s, "t")}
            ), candidates AS (
                SELECT f.key AS subject
                FROM full_keys AS f
                WHERE NOT (SELECT maintenance_on FROM {s}.store_state) AND {Waiting("concurrency_key", "f.key")}
                UNION
                SELECT e.key
                FROM exhausted_keys AS e
                WHERE NOT (SELECT maintenance_on FROM {s}.store_state) AND {Waiting("rate_limit_key", "e.key")}
            )
            """);

        _lateRecurringJobs = Condition(s, $"""
            candidates AS (
                SELECT r.name AS subject
                FROM {s}.recurring_jobs AS r
                WHERE r.state = {StoreSql.Number(RecurringJobState.Active)}
                    AND r.next_run_at < now() - @tolerance_us * interval '1 microsecond'
                UNION
                SELECT o.name
                FROM {s}.recurring_occurrences AS o
                WHERE o.state = {StoreSql.Number(RecurringOccurrenceState.Waiting)}
                    AND o.scheduled_for < now() - @tolerance_us * interval '1 microsecond'
            )
            """);
    }

    /// <summary>Evaluates the rule in the caller's transaction, which holds the lease row's lock, for the lease holder <paramref name="node"/>.</summary>
    public async Task<NotificationEvaluationResult> EvaluateAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, string node, NotificationEvaluation evaluation, CancellationToken ct)
    {
        var run = new Run(connection, transaction, node, evaluation, []);
        var rule = evaluation.Rule;
        var more = false;
        if (NotificationEvaluation.WatchesEvents(rule.Trigger))
        {
            if (await ReadVersionAsync(run, ct).ConfigureAwait(false) is not { } version)
            {
                var started = await StartVersionAsync(run, ct).ConfigureAwait(false);
                return new NotificationEvaluationResult { Started = started, Deliveries = [], More = false };
            }

            switch (rule.Trigger)
            {
                case NotificationTrigger.DeadLettered:
                    (version.Events, more) = await FireEventsAsync(run, version.Id, _deadLetters, version.Events, "dead-letter:", null, ct).ConfigureAwait(false);
                    break;
                case NotificationTrigger.RepeatedFailures:
                    (version.Events, more) = await FireEventsAsync(
                        run, version.Id, _failedAttempts, version.Events, "failure:", p => Add(p, "attempt", NpgsqlDbType.Integer, (int)rule.Threshold!.Value), ct)
                        .ConfigureAwait(false);
                    break;
                case NotificationTrigger.RecurringLate:
                    (version.Events, var moreMisses) = await FireEventsAsync(run, version.Id, _misses, version.Events, "miss:", null, ct).ConfigureAwait(false);
                    (version.Starts, var moreStarts) = await FireEventsAsync(
                        run, version.Id, _occurrenceStarts, version.Starts, "start:", p => Add(p, "tolerance_us", NpgsqlDbType.Bigint, Microseconds(rule.Tolerance!.Value)), ct)
                        .ConfigureAwait(false);
                    more = moreMisses || moreStarts;
                    break;
                default:
                    more = await FireLostNodesAsync(run, version, ct).ConfigureAwait(false);
                    break;
            }

            await SaveVersionAsync(run, version, ct).ConfigureAwait(false);
        }

        // RecurringLate's condition runs even after a full page of its events: its skips make a repeat harmless, and
        // waiting for the events to run dry would never run it under a steady load of occurrences.
        if (NotificationEvaluation.WatchesConditions(rule.Trigger))
        {
            more |= await FireConditionsAsync(run, ct).ConfigureAwait(false);
        }

        return new NotificationEvaluationResult { Started = false, Deliveries = run.Deliveries, More = more };
    }

    private async Task<StoredVersion?> ReadVersionAsync(Run run, CancellationToken ct)
    {
        await using var command = run.Command(_getVersion);
        AddVersionKey(command.Parameters, run.Evaluation.Rule);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (!await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            return null;
        }

        return new StoredVersion
        {
            Id = reader.GetInt64(0),
            Events = (reader.GetInt64(1), reader.GetInt64(2)),
            Starts = (reader.GetInt64(3), reader.GetInt64(4)),
            NodesAt = reader.GetFieldValue<DateTimeOffset>(5),
            NodesNode = reader.IsDBNull(6) ? null : reader.GetString(6),
        };
    }

    /// <returns>Whether this call recorded the version; false when another recorded it first.</returns>
    private async Task<bool> StartVersionAsync(Run run, CancellationToken ct)
    {
        await using var command = run.Command(_startVersion);
        AddVersionKey(command.Parameters, run.Evaluation.Rule);
        Add(command.Parameters, "lost_after_us", NpgsqlDbType.Bigint, Microseconds(run.Evaluation.NodeLostAfter));
        return await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false) == 1;
    }

    private async Task SaveVersionAsync(Run run, StoredVersion version, CancellationToken ct)
    {
        await using var command = run.Command(_saveVersion);
        var p = command.Parameters;
        Add(p, "id", NpgsqlDbType.Bigint, version.Id);
        Add(p, "events_xact", NpgsqlDbType.Bigint, version.Events.Xact);
        Add(p, "events_id", NpgsqlDbType.Bigint, version.Events.Id);
        Add(p, "starts_xact", NpgsqlDbType.Bigint, version.Starts.Xact);
        Add(p, "starts_id", NpgsqlDbType.Bigint, version.Starts.Id);
        Add(p, "nodes_at", NpgsqlDbType.TimestampTz, version.NodesAt);
        Add(p, "nodes_node", NpgsqlDbType.Text, version.NodesNode);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Reads the events of one statement after <paramref name="after"/>, at most MaxFirings, and fires those that fire and
    /// are not yet delivered for the rule's name, marking them delivered.
    /// </summary>
    /// <returns>
    /// The position reached: the last event read when the page was full, else the horizon, below which every event was
    /// read; and whether the page was full.
    /// </returns>
    private async Task<((long Xact, long Id) Reached, bool More)> FireEventsAsync(
        Run run, long versionId, string sql, (long Xact, long Id) after, string keyPrefix, Action<NpgsqlParameterCollection>? addParameters, CancellationToken ct)
    {
        long horizon = 0;
        var read = new List<(long Xact, long Id, string? Key, string? Subject)>();
        await using (var command = run.Command(sql))
        {
            Add(command.Parameters, "after_xact", NpgsqlDbType.Bigint, after.Xact);
            Add(command.Parameters, "after_id", NpgsqlDbType.Bigint, after.Id);
            Add(command.Parameters, "max_count", NpgsqlDbType.Integer, run.Evaluation.MaxFirings);
            addParameters?.Invoke(command.Parameters);
            await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                horizon = reader.GetInt64(0);
                if (reader.IsDBNull(1))
                {
                    continue;
                }

                var fires = !reader.IsDBNull(3) && !reader.IsDBNull(4) && reader.GetBoolean(5);
                read.Add((
                    reader.GetInt64(1),
                    reader.GetInt64(2),
                    fires ? keyPrefix + reader.GetInt64(3).ToString(CultureInfo.InvariantCulture) : null,
                    fires ? reader.GetString(4) : null));
            }
        }

        // Transaction ids are the server's own: a database restored or replicated into another cluster can find its stored
        // positions ahead of every transaction there. The position is kept, so nothing is alerted twice, and that is
        // logged, since the version alerts nothing more until the counter passes it.
        if (horizon < after.Xact && _positionsAhead.TryAdd(versionId, true))
        {
            PostgreSqlLog.NotificationEventPositionsAhead(
                _logger, ConfigurationText.Escape(run.Evaluation.Rule.Name), _schema, after.Xact, horizon);
        }

        await FireOnceAsync(run, read.Where(e => e.Key is not null).Select(e => (e.Key!, e.Subject!)).ToList(), ct).ConfigureAwait(false);
        var more = read.Count == run.Evaluation.MaxFirings;
        var reached = more ? (read[^1].Xact, read[^1].Id) : (horizon, 0L);
        return (reached.CompareTo(after) > 0 ? reached : after, more);
    }

    /// <summary>
    /// Fires the rule for the nodes lost after the version's point, by heartbeat and node id, at most MaxFirings: those
    /// whose latest heartbeat is at least NodeLostAfter old and that recorded no clean stop after it.
    /// </summary>
    /// <returns>Whether MaxFirings nodes were read, so more may wait.</returns>
    private async Task<bool> FireLostNodesAsync(Run run, StoredVersion version, CancellationToken ct)
    {
        DateTimeOffset lostAt = default;
        var lost = new List<(string Node, DateTimeOffset At)>();
        await using (var command = run.Command(_lostNodes))
        {
            Add(command.Parameters, "lost_after_us", NpgsqlDbType.Bigint, Microseconds(run.Evaluation.NodeLostAfter));
            Add(command.Parameters, "after_at", NpgsqlDbType.TimestampTz, version.NodesAt);
            Add(command.Parameters, "after_node", NpgsqlDbType.Text, version.NodesNode);
            Add(command.Parameters, "max_count", NpgsqlDbType.Integer, run.Evaluation.MaxFirings);
            await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                lostAt = reader.GetFieldValue<DateTimeOffset>(0);
                if (!reader.IsDBNull(1))
                {
                    lost.Add((reader.GetString(1), reader.GetFieldValue<DateTimeOffset>(2)));
                }
            }
        }

        await FireOnceAsync(
            run,
            lost.ConvertAll(n => (string.Create(CultureInfo.InvariantCulture, $"node:{n.Node}@{n.At.UtcTicks}"), n.Node)),
            ct).ConfigureAwait(false);
        var more = lost.Count == run.Evaluation.MaxFirings;
        if (more)
        {
            (version.NodesAt, version.NodesNode) = (lost[^1].At, lost[^1].Node);
        }
        else if (lostAt >= version.NodesAt)
        {
            (version.NodesAt, version.NodesNode) = (lostAt, null);
        }

        return more;
    }

    /// <summary>
    /// Fires the rule once for each event not yet marked delivered for its name, in order, and marks each one it fired
    /// with its delivery, also when the delivery is suppressed.
    /// </summary>
    private async Task FireOnceAsync(Run run, List<(string Key, string Subject)> events, CancellationToken ct)
    {
        if (events.Count == 0)
        {
            return;
        }

        var rule = run.Evaluation.Rule.Name;
        var marked = new HashSet<string>(StringComparer.Ordinal);
        await using (var command = run.Command(_getMarks))
        {
            Add(command.Parameters, "rule", NpgsqlDbType.Text, rule);
            Add(command.Parameters, "events", NpgsqlDbType.Array | NpgsqlDbType.Text, events.ConvertAll(e => e.Key).ToArray());
            await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                marked.Add(reader.GetString(0));
            }
        }

        var keys = new List<string>();
        var deliveries = new List<long>();
        foreach (var (key, subject) in events)
        {
            if (marked.Add(key))
            {
                keys.Add(key);
                deliveries.Add((await FireAsync(run, subject, ct).ConfigureAwait(false)).Id);
            }
        }

        if (keys.Count == 0)
        {
            return;
        }

        await using var insert = run.Command(_insertMarks);
        Add(insert.Parameters, "rule", NpgsqlDbType.Text, rule);
        Add(insert.Parameters, "events", NpgsqlDbType.Array | NpgsqlDbType.Text, keys.ToArray());
        Add(insert.Parameters, "deliveries", NpgsqlDbType.Array | NpgsqlDbType.Bigint, deliveries.ToArray());
        await insert.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Fires the rule for the subjects its condition holds for now that it does not skip, at most MaxFirings, in the order
    /// of their subjects.
    /// </summary>
    /// <returns>Whether MaxFirings subjects were fired, so more may wait.</returns>
    private async Task<bool> FireConditionsAsync(Run run, CancellationToken ct)
    {
        var rule = run.Evaluation.Rule;
        if (rule.Trigger == NotificationTrigger.FailureRate)
        {
            await CountRatesAsync(run, ct).ConfigureAwait(false);
        }

        var subjects = new List<string>();
        await using (var command = run.Command(rule.Trigger switch
        {
            NotificationTrigger.FailureRate => _failingNames,
            NotificationTrigger.QueueDepth => _deepQueues,
            NotificationTrigger.ThrottleStarved => _starvedKeys,
            _ => _lateRecurringJobs,
        }))
        {
            var p = command.Parameters;
            Add(p, "rule", NpgsqlDbType.Text, rule.Name);
            Add(p, "max_count", NpgsqlDbType.Integer, run.Evaluation.MaxFirings);
            switch (rule.Trigger)
            {
                case NotificationTrigger.FailureRate:
                    Add(p, "threshold", NpgsqlDbType.Double, rule.Threshold!.Value);
                    Add(p, "window_us", NpgsqlDbType.Bigint, Microseconds(rule.Window!.Value));
                    break;
                case NotificationTrigger.QueueDepth:
                    Add(p, "depth", NpgsqlDbType.Bigint, (long)rule.Threshold!.Value);
                    break;
                default:
                    Add(p, "tolerance_us", NpgsqlDbType.Bigint, Microseconds(rule.Tolerance!.Value));
                    break;
            }

            await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                subjects.Add(reader.GetString(0));
            }
        }

        foreach (var subject in subjects)
        {
            await FireAsync(run, subject, ct).ConfigureAwait(false);
        }

        return subjects.Count == run.Evaluation.MaxFirings;
    }

    /// <summary>
    /// Brings the failure-rate counts up to date: starts them at the latest transition when none were kept, counts up to
    /// <see cref="_maxRatePages"/> pages of the transitions after the last one counted, and drops the counts no window can
    /// reach.
    /// </summary>
    private async Task CountRatesAsync(Run run, CancellationToken ct)
    {
        await using (var command = run.Command(_startRates))
        {
            await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        var behind = true;
        for (var page = 0; page < _maxRatePages && behind; page++)
        {
            await using var command = run.Command(_countRates);
            behind = await command.ExecuteScalarAsync(ct).ConfigureAwait(false) is int counted && counted == _ratePageSize;
        }

        if (behind && Interlocked.Exchange(ref _ratesBehind, 1) == 0)
        {
            PostgreSqlLog.NotificationRatesBehind(_logger, _schema, _maxRatePages * _ratePageSize);
        }
        else if (!behind && Interlocked.Exchange(ref _ratesBehind, 0) == 1)
        {
            PostgreSqlLog.NotificationRatesCaughtUp(_logger, _schema);
        }

        await using (var command = run.Command(_pruneRates))
        {
            await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
    }

    /// <summary>Creates the delivery of the rule's firing for a subject, and adds it to the evaluation's.</summary>
    private async Task<NotificationDelivery> FireAsync(Run run, string subject, CancellationToken ct)
    {
        var rule = run.Evaluation.Rule;
        var firing = new NotificationFiring
        {
            Rule = rule.Name,
            Subject = subject,
            Cooldown = rule.Cooldown,
            MaxDeliveriesPerCooldown = run.Evaluation.MaxDeliveriesPerCooldown,
        };
        var created = await _decide(run.Connection, run.Transaction, run.Node, firing, ct).ConfigureAwait(false);
        run.Deliveries.Add(created);
        return created;
    }

    /// <summary>
    /// A condition's statement: <paramref name="candidates"/> defines a CTE named candidates, after any it needs, with a
    /// subject column; of those, the subjects whose subject cooldown is not open and that the cap did not already
    /// suppress in the rule's open rule cooldown, in order, at most @max_count of them.
    /// </summary>
    private static string Condition(string s, string candidates) => $"""
        WITH RECURSIVE {candidates}, open_rule_cooldown AS MATERIALIZED ({PostgreSqlAlertsStore.OpenRuleCooldown(s, "@rule")})
        SELECT c.subject
        FROM candidates AS c
        WHERE NOT {PostgreSqlAlertsStore.SubjectCooldownOpen(s, "@rule", "c.subject")}
            AND NOT EXISTS (
                SELECT FROM {s}.notification_deliveries AS x
                JOIN open_rule_cooldown AS r ON x.rule_cooldown = r.id
                WHERE x.is_capped AND x.subject = c.subject)
        ORDER BY c.subject
        LIMIT @max_count
        """;

    /// <summary>The version's key: its name, trigger, and threshold and tolerance, 'NaN' and -1 for none.</summary>
    private static void AddVersionKey(NpgsqlParameterCollection parameters, NotificationRule rule)
    {
        Add(parameters, "rule", NpgsqlDbType.Text, rule.Name);
        Add(parameters, "trigger", NpgsqlDbType.Integer, (int)rule.Trigger);
        Add(parameters, "threshold", NpgsqlDbType.Double, rule.Threshold ?? double.NaN);
        Add(parameters, "tolerance_ticks", NpgsqlDbType.Bigint, rule.Tolerance?.Ticks ?? -1L);
    }

    // Durations are whole microseconds times a microsecond, an interval of time only: an interval of days would be
    // counted in the session's time zone, which makes a day across a daylight saving change 23 or 25 hours.
    private static long Microseconds(TimeSpan duration) => duration.Ticks / TimeSpan.TicksPerMicrosecond;

    private static void Add(NpgsqlParameterCollection parameters, string name, NpgsqlDbType type, object? value) =>
        parameters.Add(new NpgsqlParameter(name, type) { Value = value ?? DBNull.Value });

    /// <summary>One evaluation in progress: its transaction, the lease holder, the rule and settings, and the deliveries it created.</summary>
    private sealed record Run(
        NpgsqlConnection Connection, NpgsqlTransaction Transaction, string Node, NotificationEvaluation Evaluation, List<NotificationDelivery> Deliveries)
    {
        public NpgsqlCommand Command(string sql) => new(sql, Connection, Transaction);
    }

    /// <summary>A rule version as stored: how far it has read its events, its occurrences' jobs and its lost nodes.</summary>
    private sealed class StoredVersion
    {
        public required long Id { get; init; }

        public required (long Xact, long Id) Events { get; set; }

        public required (long Xact, long Id) Starts { get; set; }

        public required DateTimeOffset NodesAt { get; set; }

        public string? NodesNode { get; set; }
    }
}
