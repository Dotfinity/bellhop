using System.Globalization;
using Bellhop.Jobs;
using Bellhop.Notifications;
using Bellhop.Scheduling;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using static Bellhop.Sqlite.Storage.SqliteJobStore;

namespace Bellhop.Sqlite.Storage;

/// <summary>
/// The SQLite store's evaluation of one notification rule, inside the write transaction of
/// <see cref="SqliteAlertsStore.EvaluateRuleAsync"/>, which has checked the lease. It reads every namespace: the alerts
/// are the whole store's.
/// </summary>
/// <remarks>
/// <para>
/// Events are positioned by their ids alone. SQLite has one writer at a time and the ids are AUTOINCREMENT, so ids are
/// committed in the order they are drawn and a committed id is never reused: no row can appear behind a position once
/// it was passed.
/// The PostgreSQL store needs a transaction id with each position, and a horizon, for that; this store does not.
/// </para>
/// <para>
/// Failure rates are counted from the transitions by id, after the last one counted, into cumulative counts per job
/// name and minute, as in the PostgreSQL store. A window is counted in whole minutes, so its start may be up to a
/// minute late.
/// </para>
/// </remarks>
internal sealed class SqliteRuleEvaluator
{
    // A failure-rate evaluation counts at most this many pages of transitions; the rest wait for the next one.
    private const int _ratePageSize = 10_000;
    private const int _maxRatePages = 3;

    // The most counts per job name one evaluation drops: a minute's row each minute is all the steady state adds.
    private const int _ratePrunePerName = 100;

    // A threshold or tolerance the trigger does not read is stored as -1 (no setting is negative), so the unique key
    // compares every version as values: SQLite keeps a NaN as NULL.
    private const double _noThreshold = -1;
    private const long _noTolerance = -1;

    private readonly Func<Scope, string, NotificationFiring, CancellationToken, Task<NotificationDelivery>> _decide;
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
    private readonly string _rateProgress;
    private readonly string _ratePage;
    private readonly string _runningRates;
    private readonly string _saveRateCount;
    private readonly string _saveRateTotal;
    private readonly string _saveRateProgress;
    private readonly string _pruneRates;
    private readonly string _failingNames;
    private readonly string _deepQueues;
    private readonly string _starvedKeys;
    private readonly string _lateRecurringJobs;
    private readonly string _tablePrefix;
    private readonly ILogger _logger;

    // 1 while the failure-rate counts lag the transitions, so falling behind and catching up are each logged once.
    private int _ratesBehind;

    /// <param name="sql">The store's statements, for its table names.</param>
    /// <param name="tablePrefix">The store's table prefix, which the logs name.</param>
    /// <param name="decide">
    /// Creates a firing's delivery in the evaluation's write, Pending or Suppressed as the cooldowns and cap decide.
    /// </param>
    /// <param name="logger">The store's logger.</param>
    public SqliteRuleEvaluator(
        SqliteStoreSql sql,
        string tablePrefix,
        Func<Scope, string, NotificationFiring, CancellationToken, Task<NotificationDelivery>> decide,
        ILogger logger)
    {
        _decide = decide;
        _tablePrefix = tablePrefix;
        _logger = logger;
        var jobs = sql.Jobs;
        var transitions = sql.JobTransitions;
        var versions = sql.NotificationRuleVersions;
        var totals = sql.NotificationRateTotals;
        var counts = sql.NotificationRateCounts;
        var enqueued = SqliteStoreSql.Number(JobState.Enqueued);
        var processing = SqliteStoreSql.Number(JobState.Processing);
        var failedReasons = string.Join(
            ", ", NotificationEvaluation.FailedAttemptReasons.Order().Select(static reason => SqliteStoreSql.Number(reason)));
        var minute = TimeSpan.TicksPerMinute.ToString(CultureInfo.InvariantCulture);

        const string VersionKey = "rule = @rule AND \"trigger\" = @trigger AND threshold = @threshold AND tolerance_ticks = @tolerance_ticks";

        _getVersion = $"SELECT id, events_id, starts_id, nodes_at, nodes_node FROM {versions} WHERE {VersionKey}";

        // The version starts at the store's present: every event stored by now, and every node lost by now, is before it.
        _startVersion = $"""
            INSERT INTO {versions} (rule, "trigger", threshold, tolerance_ticks, started_at, events_id, starts_id, nodes_at, nodes_node)
            VALUES (@rule, @trigger, @threshold, @tolerance_ticks, @now,
                CASE WHEN @trigger = {SqliteStoreSql.Number(NotificationTrigger.RecurringLate)}
                    THEN (SELECT coalesce(max(m.id), 0) FROM {sql.RecurringMisses} AS m)
                    ELSE (SELECT coalesce(max(t.id), 0) FROM {transitions} AS t) END,
                (SELECT coalesce(max(j.id), 0) FROM {jobs} AS j), @nodes_at, NULL)
            """;

        _saveVersion = $"""
            UPDATE {versions}
            SET events_id = @events_id, starts_id = @starts_id, nodes_at = @nodes_at, nodes_node = @nodes_node
            WHERE id = @id
            """;

        // Each event statement returns, oldest first: the event's position, its key's id, its subject and whether it fires.
        // The literals match the partial indexes' predicates, which SQLite needs to use them.
        _deadLetters = $"""
            SELECT t.id, t.id, printf('%019d', t.job_id), 1
            FROM {transitions} AS t
            WHERE t.to_state = {SqliteStoreSql.Number(JobState.DeadLettered)} AND t.id > @after_id
            ORDER BY t.id
            LIMIT @max_count
            """;

        _failedAttempts = $"""
            SELECT t.id, t.id, printf('%019d', t.job_id), 1
            FROM {transitions} AS t
            WHERE t.reason IN ({failedReasons}) AND t.attempt = @attempt AND t.id > @after_id
            ORDER BY t.id
            LIMIT @max_count
            """;

        _misses = $"""
            SELECT m.id, m.id, m.name, 1
            FROM {sql.RecurringMisses} AS m
            WHERE m.id > @after_id
            ORDER BY m.id
            LIMIT @max_count
            """;

        // A job whose occurrence is no longer stored cannot be judged late, and fires nothing.
        _occurrenceStarts = $"""
            SELECT j.id, o.id, o.name, coalesce(j.created_at > o.scheduled_for + @tolerance_ticks, 0)
            FROM {jobs} AS j
            LEFT JOIN {sql.RecurringOccurrences} AS o ON o.id = j.occurrence_id
            WHERE j.occurrence_id IS NOT NULL AND j.id > @after_id
            ORDER BY j.id
            LIMIT @max_count
            """;

        // A null @after_node reads no node at @after_at: every one there was read.
        _lostNodes = $"""
            SELECT n.node, n.last_heartbeat_at
            FROM {sql.Nodes} AS n
            WHERE n.stopped_at IS NULL AND n.last_heartbeat_at <= @lost_at AND n.last_heartbeat_at >= @after_at
                AND (n.last_heartbeat_at > @after_at OR n.node > @after_node)
            ORDER BY n.last_heartbeat_at, n.node
            LIMIT @max_count
            """;

        _getMarks = $"SELECT event FROM {sql.NotificationEventMarks} WHERE rule = @rule AND event IN (SELECT value FROM json_each(@events))";

        _insertMarks = $"""
            INSERT INTO {sql.NotificationEventMarks} (rule, event, delivery_id)
            SELECT @rule, e.value, d.value
            FROM json_each(@events) AS e
            JOIN json_each(@deliveries) AS d ON d.key = e.key
            """;

        _startRates = $"""
            INSERT OR IGNORE INTO {sql.NotificationRateProgress} (singleton, last_transition)
            SELECT 1, coalesce(max(t.id), 0) FROM {transitions} AS t
            """;

        _rateProgress = $"SELECT last_transition FROM {sql.NotificationRateProgress} WHERE singleton = 1";

        _ratePage = $"""
            SELECT count(*), max(p.id)
            FROM (SELECT t.id FROM {transitions} AS t WHERE t.id > @after ORDER BY t.id LIMIT {_ratePageSize}) AS p
            """;

        // The page's ended attempts, each given its job's name (a removed job's are skipped), counted per name and minute
        // in UTC ticks. A minute before its name's latest counts row is counted in that row, so the rows stay cumulative.
        // Returns the cumulative counts each name has at the end of each minute the page changed.
        _runningRates = $"""
            WITH counted AS (
                SELECT e.name, e.minute, count(*) AS attempts, sum(e.failed) AS failures
                FROM (
                    SELECT (SELECT j.name FROM {jobs} AS j WHERE j.id = t.job_id) AS name, t.at - t.at % {minute} AS minute,
                        t.reason IN ({failedReasons}) AS failed
                    FROM {transitions} AS t
                    WHERE t.id > @after AND t.id <= @through
                        AND (t.reason IN ({failedReasons})
                            OR (t.from_state = {processing} AND t.to_state = {SqliteStoreSql.Number(JobState.Succeeded)}))
                ) AS e
                WHERE e.name IS NOT NULL
                GROUP BY e.name, e.minute
            ), placed AS (
                SELECT x.name, x.minute, sum(x.attempts) AS attempts, sum(x.failures) AS failures
                FROM (
                    SELECT c.name, max(c.minute, coalesce(t.minute, c.minute)) AS minute, c.attempts, c.failures
                    FROM counted AS c
                    LEFT JOIN {totals} AS t ON t.name = c.name
                ) AS x
                GROUP BY x.name, x.minute
            )
            SELECT p.name, p.minute,
                coalesce(t.attempts, 0) + sum(p.attempts) OVER w,
                coalesce(t.failures, 0) + sum(p.failures) OVER w
            FROM placed AS p
            LEFT JOIN {totals} AS t ON t.name = p.name
            WINDOW w AS (PARTITION BY p.name ORDER BY p.minute)
            ORDER BY p.name, p.minute
            """;

        _saveRateCount = $"""
            INSERT INTO {counts} (name, minute, attempts, failures) VALUES (@name, @minute, @attempts, @failures)
            ON CONFLICT (name, minute) DO UPDATE SET attempts = excluded.attempts, failures = excluded.failures
            """;

        _saveRateTotal = $"""
            INSERT INTO {totals} (name, attempts, failures, minute) VALUES (@name, @attempts, @failures, @minute)
            ON CONFLICT (name) DO UPDATE SET attempts = excluded.attempts, failures = excluded.failures, minute = excluded.minute
            """;

        _saveRateProgress = $"UPDATE {sql.NotificationRateProgress} SET last_transition = @through WHERE singleton = 1";

        // Per job name, the rows older than the latest one before @kept_before, which a window reaching that far back
        // starts from, at most RatePrunePerName of them, oldest first. The rest go at the next evaluation.
        _pruneRates = $"""
            DELETE FROM {counts}
            WHERE (name, minute) IN (
                SELECT d.name, d.minute
                FROM (
                    SELECT c.name, c.minute, row_number() OVER (PARTITION BY c.name ORDER BY c.minute) AS place
                    FROM {totals} AS t
                    JOIN {counts} AS c ON c.name = t.name
                        AND c.minute < (
                            SELECT k.minute FROM {counts} AS k
                            WHERE k.name = t.name AND k.minute < @kept_before
                            ORDER BY k.minute DESC
                            LIMIT 1)
                ) AS d
                WHERE d.place <= {_ratePrunePerName})
            """;

        // The ended attempts in the window are the totals less the latest counts at or before its start.
        _failingNames = Condition(sql, $"""
            candidates AS (
                SELECT t.name AS subject
                FROM {totals} AS t
                LEFT JOIN {counts} AS b ON b.name = t.name AND b.minute = (
                    SELECT k.minute FROM {counts} AS k
                    WHERE k.name = t.name AND k.minute <= @window_start
                    ORDER BY k.minute DESC
                    LIMIT 1)
                WHERE t.attempts > coalesce(b.attempts, 0)
                    AND CAST(t.failures - coalesce(b.failures, 0) AS REAL) / (t.attempts - coalesce(b.attempts, 0)) > @threshold
            )
            """);

        // The queues with a waiting job, one index probe each, and of those the ones with a job past the threshold's
        // place, so a probe reads no more than the threshold's jobs, however deep the queue is.
        _deepQueues = Condition(sql, $"""
            queues AS (
                SELECT (SELECT min(j.queue) FROM {jobs} AS j WHERE j.state = {enqueued}) AS queue
                UNION ALL
                SELECT (SELECT min(j.queue) FROM {jobs} AS j WHERE j.state = {enqueued} AND j.queue > q.queue)
                FROM queues AS q
                WHERE q.queue IS NOT NULL
            ), candidates AS (
                SELECT q.queue AS subject
                FROM queues AS q
                WHERE q.queue IS NOT NULL
                    AND EXISTS (SELECT 1 FROM {jobs} AS d WHERE d.state = {enqueued} AND d.queue = q.queue LIMIT 1 OFFSET @depth)
            )
            """);

        // A key is at its limit as a claim judges it, and one of the jobs it holds back, in a queue that is not paused, has
        // waited longer than the tolerance since it last entered Enqueued.
        string Waiting(string keyColumn, string key) => $"""
            EXISTS (
                SELECT 1 FROM {jobs} AS w
                LEFT JOIN {sql.Queues} AS q ON q.name = w.queue
                WHERE w.state = {enqueued} AND w.{keyColumn} = {key}
                    AND w.enqueued_at < @due_before AND coalesce(q.is_paused, 0) = 0)
            """;
        _starvedKeys = Condition(sql, $"""
            full_keys AS MATERIALIZED (
                SELECT p.concurrency_key AS key
                FROM {jobs} AS p
                LEFT JOIN {sql.Throttles} AS t ON t.key = p.concurrency_key
                WHERE p.state = {processing} AND p.concurrency_key IS NOT NULL
                GROUP BY p.concurrency_key
                HAVING count(*) >= coalesce(max(t.concurrency_key_max), 1)
            ), exhausted_keys AS MATERIALIZED (
                SELECT t.key FROM {sql.Throttles} AS t WHERE {sql.RateExhausted("t")}
            ), candidates AS (
                SELECT f.key AS subject
                FROM full_keys AS f
                WHERE (SELECT maintenance_on FROM {sql.StoreState}) = 0 AND {Waiting("concurrency_key", "f.key")}
                UNION
                SELECT e.key
                FROM exhausted_keys AS e
                WHERE (SELECT maintenance_on FROM {sql.StoreState}) = 0 AND {Waiting("rate_limit_key", "e.key")}
            )
            """);

        _lateRecurringJobs = Condition(sql, $"""
            candidates AS (
                SELECT r.name AS subject
                FROM {sql.RecurringJobs} AS r
                WHERE r.state = {SqliteStoreSql.Number(RecurringJobState.Active)} AND r.next_run_at < @due_before
                UNION
                SELECT o.name
                FROM {sql.RecurringOccurrences} AS o
                WHERE o.state = {SqliteStoreSql.Number(RecurringOccurrenceState.Waiting)} AND o.scheduled_for < @due_before
            )
            """);
    }

    /// <summary>Evaluates the rule in the caller's write, which checked the lease, for the lease holder <paramref name="node"/>.</summary>
    public async Task<NotificationEvaluationResult> EvaluateAsync(Scope scope, string node, NotificationEvaluation evaluation, CancellationToken ct)
    {
        var run = new Run(scope, node, evaluation, []);
        var rule = evaluation.Rule;
        var more = false;
        if (NotificationEvaluation.WatchesEvents(rule.Trigger))
        {
            if (await ReadVersionAsync(run, ct).ConfigureAwait(false) is not { } version)
            {
                await StartVersionAsync(run, ct).ConfigureAwait(false);
                return new NotificationEvaluationResult { Started = true, Deliveries = [], More = false };
            }

            switch (rule.Trigger)
            {
                case NotificationTrigger.DeadLettered:
                    (version.Events, more) = await FireEventsAsync(run, _deadLetters, version.Events, "dead-letter:", null, ct).ConfigureAwait(false);
                    break;
                case NotificationTrigger.RepeatedFailures:
                    (version.Events, more) = await FireEventsAsync(
                        run, _failedAttempts, version.Events, "failure:", p => Add(p, "attempt", SqliteType.Integer, (long)rule.Threshold!.Value), ct)
                        .ConfigureAwait(false);
                    break;
                case NotificationTrigger.RecurringLate:
                    (version.Events, var moreMisses) = await FireEventsAsync(run, _misses, version.Events, "miss:", null, ct).ConfigureAwait(false);
                    (version.Starts, var moreStarts) = await FireEventsAsync(
                        run, _occurrenceStarts, version.Starts, "start:", p => AddDuration(p, "tolerance_ticks", rule.Tolerance!.Value), ct)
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
        await using var command = run.Scope.Command(_getVersion);
        AddVersionKey(command.Parameters, run.Evaluation.Rule);
        return await ReadFirstAsync(
            command,
            static r => new StoredVersion
            {
                Id = r.GetInt64(0),
                Events = r.GetInt64(1),
                Starts = r.GetInt64(2),
                NodesAt = ReadTime(r, 3),
                NodesNode = ReadText(r, 4),
            },
            ct).ConfigureAwait(false);
    }

    private async Task StartVersionAsync(Run run, CancellationToken ct)
    {
        await using var command = run.Scope.Command(_startVersion);
        AddVersionKey(command.Parameters, run.Evaluation.Rule);
        AddTime(command.Parameters, "nodes_at", TimeBefore(run.Scope.Now, run.Evaluation.NodeLostAfter));
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private async Task SaveVersionAsync(Run run, StoredVersion version, CancellationToken ct)
    {
        await using var command = run.Scope.Command(_saveVersion);
        var p = command.Parameters;
        Add(p, "id", SqliteType.Integer, version.Id);
        Add(p, "events_id", SqliteType.Integer, version.Events);
        Add(p, "starts_id", SqliteType.Integer, version.Starts);
        AddTime(p, "nodes_at", version.NodesAt);
        Add(p, "nodes_node", SqliteType.Text, version.NodesNode);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Reads the events of one statement after position <paramref name="after"/>, at most MaxFirings, and fires those that
    /// fire and are not yet delivered for the rule's name, marking them delivered.
    /// </summary>
    /// <returns>The position reached, the last event read, and whether the page was full.</returns>
    private async Task<(long Reached, bool More)> FireEventsAsync(
        Run run, string sql, long after, string keyPrefix, Action<SqliteParameterCollection>? addParameters, CancellationToken ct)
    {
        IReadOnlyList<(long Position, string? Key, string? Subject)> read;
        await using (var command = run.Scope.Command(sql))
        {
            Add(command.Parameters, "after_id", SqliteType.Integer, after);
            Add(command.Parameters, "max_count", SqliteType.Integer, run.Evaluation.MaxFirings);
            addParameters?.Invoke(command.Parameters);
            read = await ReadAllAsync(
                command,
                r =>
                {
                    var fires = !r.IsDBNull(1) && !r.IsDBNull(2) && r.GetBoolean(3);
                    return (
                        r.GetInt64(0),
                        fires ? keyPrefix + r.GetInt64(1).ToString(CultureInfo.InvariantCulture) : null,
                        fires ? r.GetString(2) : null);
                },
                ct).ConfigureAwait(false);
        }

        await FireOnceAsync(run, [.. read.Where(e => e.Key is not null).Select(e => (e.Key!, e.Subject!))], ct).ConfigureAwait(false);
        return (read.Count > 0 ? read[^1].Position : after, read.Count == run.Evaluation.MaxFirings);
    }

    /// <summary>
    /// Fires the rule for the nodes lost after the version's point, by heartbeat and node id, at most MaxFirings: those
    /// whose latest heartbeat is at least NodeLostAfter old and that recorded no clean stop after it.
    /// </summary>
    /// <returns>Whether MaxFirings nodes were read, so more may wait.</returns>
    private async Task<bool> FireLostNodesAsync(Run run, StoredVersion version, CancellationToken ct)
    {
        var lostAt = TimeBefore(run.Scope.Now, run.Evaluation.NodeLostAfter);
        IReadOnlyList<(string Node, DateTimeOffset At)> lost;
        await using (var command = run.Scope.Command(_lostNodes))
        {
            AddTime(command.Parameters, "lost_at", lostAt);
            AddTime(command.Parameters, "after_at", version.NodesAt);
            Add(command.Parameters, "after_node", SqliteType.Text, version.NodesNode);
            Add(command.Parameters, "max_count", SqliteType.Integer, run.Evaluation.MaxFirings);
            lost = await ReadAllAsync(command, static r => (r.GetString(0), ReadTime(r, 1)), ct).ConfigureAwait(false);
        }

        await FireOnceAsync(
            run,
            [.. lost.Select(n => (string.Create(CultureInfo.InvariantCulture, $"node:{n.Node}@{n.At.UtcTicks}"), n.Node))],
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
        await using (var command = run.Scope.Command(_getMarks))
        {
            Add(command.Parameters, "rule", SqliteType.Text, rule);
            Add(command.Parameters, "events", SqliteType.Text, SqliteJobStore.Json.Strings(events.ConvertAll(e => e.Key)));
            marked.UnionWith(await ReadAllAsync(command, static r => r.GetString(0), ct).ConfigureAwait(false));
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

        await using var insert = run.Scope.Command(_insertMarks);
        Add(insert.Parameters, "rule", SqliteType.Text, rule);
        Add(insert.Parameters, "events", SqliteType.Text, SqliteJobStore.Json.Strings(keys));
        Add(insert.Parameters, "deliveries", SqliteType.Text, SqliteJobStore.Json.Numbers(deliveries));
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
            await CountRatesAsync(run.Scope, ct).ConfigureAwait(false);
        }

        IReadOnlyList<string> subjects;
        await using (var command = run.Scope.Command(rule.Trigger switch
        {
            NotificationTrigger.FailureRate => _failingNames,
            NotificationTrigger.QueueDepth => _deepQueues,
            NotificationTrigger.ThrottleStarved => _starvedKeys,
            _ => _lateRecurringJobs,
        }))
        {
            var p = command.Parameters;
            Add(p, "rule", SqliteType.Text, rule.Name);
            Add(p, "max_count", SqliteType.Integer, run.Evaluation.MaxFirings);
            switch (rule.Trigger)
            {
                case NotificationTrigger.FailureRate:
                    Add(p, "threshold", SqliteType.Real, rule.Threshold!.Value);
                    AddTime(p, "window_start", TimeBefore(run.Scope.Now, rule.Window!.Value));
                    break;
                case NotificationTrigger.QueueDepth:
                    Add(p, "depth", SqliteType.Integer, (long)rule.Threshold!.Value);
                    break;
                default:
                    AddTime(p, "due_before", TimeBefore(run.Scope.Now, rule.Tolerance!.Value));
                    break;
            }

            subjects = await ReadAllAsync(command, static r => r.GetString(0), ct).ConfigureAwait(false);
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
    private async Task CountRatesAsync(Scope scope, CancellationToken ct)
    {
        await using (var command = scope.Command(_startRates))
        {
            await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        var behind = true;
        for (var page = 0; page < _maxRatePages && behind; page++)
        {
            behind = await CountRatePageAsync(scope, ct).ConfigureAwait(false) == _ratePageSize;
        }

        if (behind && Interlocked.Exchange(ref _ratesBehind, 1) == 0)
        {
            SqliteLog.NotificationRatesBehind(_logger, _tablePrefix, _maxRatePages * _ratePageSize);
        }
        else if (!behind && Interlocked.Exchange(ref _ratesBehind, 0) == 1)
        {
            SqliteLog.NotificationRatesCaughtUp(_logger, _tablePrefix);
        }

        await using (var command = scope.Command(_pruneRates))
        {
            AddTime(command.Parameters, "kept_before", TimeBefore(scope.Now, NotificationRule.MaxDuration));
            await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
    }

    /// <summary>Counts one page of the transitions after the last one counted, and moves past it.</summary>
    /// <returns>How many transitions the page held.</returns>
    private async Task<long> CountRatePageAsync(Scope scope, CancellationToken ct)
    {
        long after;
        await using (var command = scope.Command(_rateProgress))
        {
            after = await ReadSingleAsync(command, static r => r.GetInt64(0), ct).ConfigureAwait(false);
        }

        (long Count, long Through) page;
        await using (var command = scope.Command(_ratePage))
        {
            Add(command.Parameters, "after", SqliteType.Integer, after);
            page = await ReadSingleAsync(command, r => (r.GetInt64(0), r.IsDBNull(1) ? after : r.GetInt64(1)), ct).ConfigureAwait(false);
        }

        if (page.Count == 0)
        {
            return 0;
        }

        IReadOnlyList<(string Name, long Minute, long Attempts, long Failures)> running;
        await using (var command = scope.Command(_runningRates))
        {
            Add(command.Parameters, "after", SqliteType.Integer, after);
            Add(command.Parameters, "through", SqliteType.Integer, page.Through);
            running = await ReadAllAsync(command, static r => (r.GetString(0), r.GetInt64(1), r.GetInt64(2), r.GetInt64(3)), ct)
                .ConfigureAwait(false);
        }

        await using (var counts = scope.Command(_saveRateCount))
        await using (var totals = scope.Command(_saveRateTotal))
        {
            for (var i = 0; i < running.Count; i++)
            {
                await SaveRateAsync(counts, running[i], ct).ConfigureAwait(false);

                // The rows are by name and minute: a name's last row is its total.
                if (i == running.Count - 1 || !string.Equals(running[i].Name, running[i + 1].Name, StringComparison.Ordinal))
                {
                    await SaveRateAsync(totals, running[i], ct).ConfigureAwait(false);
                }
            }
        }

        await using (var command = scope.Command(_saveRateProgress))
        {
            Add(command.Parameters, "through", SqliteType.Integer, page.Through);
            await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        return page.Count;
    }

    private static async Task SaveRateAsync(SqliteCommand command, (string Name, long Minute, long Attempts, long Failures) row, CancellationToken ct)
    {
        var p = command.Parameters;
        p.Clear();
        Add(p, "name", SqliteType.Text, row.Name);
        Add(p, "minute", SqliteType.Integer, row.Minute);
        Add(p, "attempts", SqliteType.Integer, row.Attempts);
        Add(p, "failures", SqliteType.Integer, row.Failures);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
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
        var created = await _decide(run.Scope, run.Node, firing, ct).ConfigureAwait(false);
        run.Deliveries.Add(created);
        return created;
    }

    /// <summary>
    /// A condition's statement: <paramref name="candidates"/> defines a CTE named candidates, after any it needs, with a
    /// subject column; of those, the subjects whose subject cooldown is not open and that the cap did not already
    /// suppress in the rule's open rule cooldown, in order, at most @max_count of them.
    /// </summary>
    private static string Condition(SqliteStoreSql sql, string candidates) => $"""
        WITH RECURSIVE {candidates}, open_rule_cooldown AS MATERIALIZED ({SqliteAlertsStore.OpenRuleCooldown(sql, "@rule")})
        SELECT c.subject
        FROM candidates AS c
        WHERE NOT {SqliteAlertsStore.SubjectCooldownOpen(sql, "@rule", "c.subject")}
            AND NOT EXISTS (
                SELECT 1 FROM {sql.NotificationDeliveries} AS x
                JOIN open_rule_cooldown AS r ON x.rule_cooldown = r.id
                WHERE x.is_capped = 1 AND x.subject = c.subject)
        ORDER BY c.subject
        LIMIT @max_count
        """;

    /// <summary>The version's key: its name, trigger, and threshold and tolerance, -1 for none.</summary>
    private static void AddVersionKey(SqliteParameterCollection parameters, NotificationRule rule)
    {
        Add(parameters, "rule", SqliteType.Text, rule.Name);
        Add(parameters, "trigger", SqliteType.Integer, (long)rule.Trigger);
        Add(parameters, "threshold", SqliteType.Real, rule.Threshold ?? _noThreshold);
        Add(parameters, "tolerance_ticks", SqliteType.Integer, rule.Tolerance?.Ticks ?? _noTolerance);
    }

    /// <summary>One evaluation in progress: its write, the lease holder, the rule and settings, and the deliveries it created.</summary>
    private sealed record Run(Scope Scope, string Node, NotificationEvaluation Evaluation, List<NotificationDelivery> Deliveries);

    /// <summary>A rule version as stored: how far it has read its events, its occurrences' jobs and its lost nodes.</summary>
    private sealed class StoredVersion
    {
        public required long Id { get; init; }

        public required long Events { get; set; }

        public required long Starts { get; set; }

        public required DateTimeOffset NodesAt { get; set; }

        public string? NodesNode { get; set; }
    }
}
