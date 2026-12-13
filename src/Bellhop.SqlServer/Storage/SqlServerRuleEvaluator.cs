using System.Collections.Concurrent;
using System.Data;
using System.Globalization;
using Bellhop.Hosting;
using Bellhop.Jobs;
using Bellhop.Notifications;
using Bellhop.Scheduling;
using Bellhop.SqlServer.Schema;
using Bellhop.Storage;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using static Bellhop.SqlServer.Storage.SqlServerJobStore;

namespace Bellhop.SqlServer.Storage;

/// <summary>
/// The SQL Server store's evaluation of one notification rule, inside the transaction of
/// <see cref="SqlServerAlertsStore.EvaluateRuleAsync"/>, which has taken the lease row with <c>XLOCK</c>. It reads every
/// namespace: the alerts are the whole store's.
/// </summary>
/// <remarks>
/// <para>
/// Identity ids are drawn at insert and commit out of order, so a position on ids alone could pass a row that commits
/// later. PostgreSQL positions an event by its inserting transaction's id, fixed at insert, and reads below the oldest
/// running transaction. SQL Server has no transaction id a later transaction can compare, but it has rowversions: one
/// counter per database, a fresh value for every insert and update of a row with a rowversion column, and
/// <c>MIN_ACTIVE_ROWVERSION()</c>, the lowest value an uncommitted transaction has used (the next value when none has).
/// A row's own rowversion cannot be the position, as it moves on every update of the row: by the store's own writes of
/// jobs, and by any update an operator or a later migration makes, so an old event would come back above a later position
/// and be alerted by a version that started after it.
/// </para>
/// <para>
/// So each event row keeps a position of its own, a bigint written once, in the transaction that inserts the row, and
/// never updated: a rowversion value that transaction had already used when the position was taken. A transition's
/// event_xact is <c>@@DBTS</c>, the database's last rowversion, as its column default: every transition is inserted after
/// its job's write in the same transaction, and jobs have a rowversion. An occurrence's start_xact is <c>@@DBTS</c> taken
/// by the statement after its job's insert. A record of missed instants copies its own first rowversion into event_xact
/// by the statement after its insert. While that transaction is open, <c>MIN_ACTIVE_ROWVERSION()</c> is at or below the
/// value it used, so at or below every position it wrote.
/// </para>
/// <para>
/// An evaluation reads <c>MIN_ACTIVE_ROWVERSION()</c>, the horizon, in a statement of its own, then, in the next one, the
/// events after its position and below the horizon. An event below the horizon was written by a transaction that had
/// committed when the horizon was read, so before the next statement began: it is read whether READ_COMMITTED_SNAPSHOT
/// is on (that statement's snapshot holds it) or off. Read in one statement, the snapshot could be taken before such a
/// commit and the horizon after it, and the event be passed unread. Every position written later is at or above the
/// horizon, so once the version's position reaches the horizon, no event can appear behind it: none is missed, none is
/// read twice by a version, and a version's start, the horizon when it was recorded, is after every event committed
/// before it and before every event of a transaction still open then. The event marks keep two versions of a name from
/// alerting one event twice, as on PostgreSQL.
/// </para>
/// <para>
/// The cost: one bigint per transition, occurrence and record of missed instants, and one more single-row update per
/// record of missed instants, a rare write. A transaction that writes a job and stays open, such as an application's
/// transaction that created one, holds the horizon back until it ends, which delays the events after it and never loses
/// one. Rowversions are the database's own and move with it through a restore, a database copy or a failover; rows copied
/// into another database (a bacpac import) keep their positions there, which can be ahead of that database's counter,
/// and that is logged.
/// </para>
/// <para>
/// Failure rates are counted from the transitions by primary key, after the last one counted, into cumulative counts
/// per job name and minute. A window is counted in whole minutes, so its start may be up to a minute late, and a
/// transition that commits after a higher id was counted is never counted: a rate, unlike an event, may miss one.
/// </para>
/// <para>
/// The conditions read the jobs with <c>READPAST</c>, so with READ_COMMITTED_SNAPSHOT off they do not wait for an
/// application's open transaction that created a job: a job whose row another transaction holds, as an uncommitted job
/// is invisible on PostgreSQL, is not counted at that evaluation, and the condition is judged again at the next.
/// </para>
/// </remarks>
internal sealed class SqlServerRuleEvaluator
{
    // A failure-rate evaluation counts at most this many pages of transitions; the rest wait for the next one.
    private const int _ratePageSize = 10_000;
    private const int _maxRatePages = 3;

    // The most counts per job name one evaluation drops: a minute's row each minute is all the steady state adds.
    private const int _ratePrunePerName = 100;

    // A version's threshold for a trigger that reads none: no trigger that watches events reads a negative one.
    private const double _noThreshold = -1;

    // The event keys the marks hold, at most a node's id and a prefix and a time.
    private const int _maxEventKeyLength = 250;

    private readonly Func<SqlConnection, SqlTransaction, string, NotificationFiring, CancellationToken, Task<NotificationDelivery>> _decide;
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

    // The versions whose positions this process found ahead of the database's rowversions, each logged once.
    private readonly ConcurrentDictionary<long, bool> _positionsAhead = new();

    // 1 while the failure-rate counts lag the transitions, so falling behind and catching up are each logged once.
    private int _ratesBehind;

    /// <param name="schema">The store's schema.</param>
    /// <param name="decide">
    /// Creates a firing's delivery in the evaluation's transaction, Pending or Suppressed as the cooldowns and cap decide.
    /// </param>
    /// <param name="logger">The store's logger; none when null.</param>
    public SqlServerRuleEvaluator(
        string schema,
        Func<SqlConnection, SqlTransaction, string, NotificationFiring, CancellationToken, Task<NotificationDelivery>> decide,
        ILogger? logger = null)
    {
        _decide = decide;
        _schema = schema;
        _logger = logger ?? NullLogger.Instance;
        var s = SchemaName.Quote(schema);
        var enqueued = StoreSql.Number(JobState.Enqueued);
        var processing = StoreSql.Number(JobState.Processing);
        var failedReasons = string.Join(", ", NotificationEvaluation.FailedAttemptReasons.Order().Select(static reason => StoreSql.Number(reason)));
        var now = $"""
            DECLARE @now datetime2(7) = SYSUTCDATETIME();
            DECLARE @now_ticks bigint = {StoreSql.Ticks("@now")};
            """;

        // A threshold or tolerance the trigger does not read is stored as -1, so the unique constraint compares every
        // version as values.
        const string VersionKey = "[rule] = @rule AND [trigger] = @trigger AND threshold = @threshold AND tolerance_ticks = @tolerance_ticks";

        _getVersion = $"""
            SELECT id, events_xact, events_id, starts_xact, starts_id, nodes_at, nodes_node
            FROM {s}.notification_rule_versions
            WHERE {VersionKey}
            """;

        // The version starts at the store's present: every event below the horizon, and every node lost by now, is before
        // it. Only one evaluation at a time runs under the lease's lock; the hints keep a second insert out regardless.
        _startVersion = $"""
            {now}
            DECLARE @horizon bigint = CAST(MIN_ACTIVE_ROWVERSION() AS bigint);
            INSERT INTO {s}.notification_rule_versions ([rule], [trigger], threshold, tolerance_ticks, started_at, events_xact, events_id,
                starts_xact, starts_id, nodes_at, nodes_node)
            SELECT @rule, @trigger, @threshold, @tolerance_ticks, @now, @horizon, 0, @horizon, 0, {StoreSql.FromTicks("@now_ticks - @lost_after")}, NULL
            WHERE NOT EXISTS (SELECT 1 FROM {s}.notification_rule_versions WITH (UPDLOCK, HOLDLOCK) WHERE {VersionKey});
            """;

        _saveVersion = $"""
            UPDATE {s}.notification_rule_versions
            SET events_xact = @events_xact, events_id = @events_id, starts_xact = @starts_xact, starts_id = @starts_id,
                nodes_at = @nodes_at, nodes_node = @nodes_node
            WHERE id = @id
            """;

        // The horizon in a statement of its own, before the events', for the reason the class remarks give. Two results:
        // the horizon, then the events after the position and below it, oldest first.
        static string Events(string page) => $"""
            DECLARE @horizon bigint = CAST(MIN_ACTIVE_ROWVERSION() AS bigint);
            SELECT @horizon;
            {page}
            """;

        // After (@after_xact, @after_id) in (position, id) order, as one seek range from @after_xact.
        static string After(string position, string id) =>
            $"{position} >= @after_xact AND ({position} > @after_xact OR {id} > @after_id) AND {position} < @horizon";

        // The literals match the filtered indexes' filters, which a statement needs to use them.
        _deadLetters = Events($"""
            SELECT TOP (@max_count) t.event_xact, t.id, t.id AS key_id, {StoreSql.IdText("t.job_id")} AS subject, CAST(1 AS bit) AS fires
            FROM {s}.job_transitions AS t
            WHERE t.to_state = {StoreSql.Number(JobState.DeadLettered)} AND {After("t.event_xact", "t.id")}
            ORDER BY t.event_xact, t.id;
            """);

        _failedAttempts = Events($"""
            SELECT TOP (@max_count) t.event_xact, t.id, t.id AS key_id, {StoreSql.IdText("t.job_id")} AS subject, CAST(1 AS bit) AS fires
            FROM {s}.job_transitions AS t
            WHERE t.reason IN ({failedReasons}) AND t.attempt = @attempt AND {After("t.event_xact", "t.id")}
            ORDER BY t.event_xact, t.id;
            """);

        _misses = Events($"""
            SELECT TOP (@max_count) m.event_xact, m.id, m.id AS key_id, m.name AS subject, CAST(1 AS bit) AS fires
            FROM {s}.recurring_misses AS m
            WHERE {After("m.event_xact", "m.id")}
            ORDER BY m.event_xact, m.id;
            """);

        // A start is kept on its occurrence, so one whose occurrence is no longer stored is not read, and fires nothing,
        // as on PostgreSQL; nor is one whose job is no longer stored.
        _occurrenceStarts = Events($"""
            SELECT TOP (@max_count) o.start_xact, o.id, o.id AS key_id, o.name AS subject,
                CAST(CASE WHEN {StoreSql.Ticks("j.created_at")} - {StoreSql.Ticks("o.scheduled_for")} > @tolerance THEN 1 ELSE 0 END AS bit) AS fires
            FROM {s}.recurring_occurrences AS o
            JOIN {s}.jobs AS j ON j.id = o.job_id
            WHERE {After("o.start_xact", "o.id")}
            ORDER BY o.start_xact, o.id;
            """);

        // Two results: when a node's latest heartbeat makes it lost, then the nodes lost after the version's point. A null
        // @after_node reads no node at @after_at: every one there was read.
        _lostNodes = $"""
            {now}
            DECLARE @lost_at datetime2(7) = {StoreSql.FromTicks("@now_ticks - @lost_after")};
            SELECT @lost_at;
            SELECT TOP (@max_count) x.node, x.last_heartbeat_at
            FROM {s}.nodes AS x
            WHERE x.stopped_at IS NULL AND x.last_heartbeat_at <= @lost_at AND x.last_heartbeat_at >= @after_at
                AND (x.last_heartbeat_at > @after_at OR x.node > @after_node)
            ORDER BY x.last_heartbeat_at, x.node;
            """;

        _getMarks = $"""
            SELECT event FROM {s}.notification_event_marks
            WHERE [rule] = @rule AND event IN (SELECT CAST(x.value AS nvarchar({_maxEventKeyLength})) COLLATE {StoreSql.Binary} FROM OPENJSON(@events) AS x)
            """;

        _insertMarks = $"""
            INSERT INTO {s}.notification_event_marks ([rule], event, delivery_id)
            SELECT @rule, m.event, m.delivery_id
            FROM OPENJSON(@marks) WITH (event nvarchar({_maxEventKeyLength}) '$.e', delivery_id bigint '$.d') AS m
            """;

        // Locked past, so an open transaction's transition does not hold the start back: counting starts after the latest
        // committed one, and one committing later with a higher id is counted.
        _startRates = $"""
            IF NOT EXISTS (SELECT 1 FROM {s}.notification_rate_progress WITH (UPDLOCK, HOLDLOCK))
                INSERT INTO {s}.notification_rate_progress (singleton, last_transition)
                SELECT 1, COALESCE(MAX(t.id), 0) FROM {s}.job_transitions AS t WITH (READPAST);
            """;

        // One page of transitions after the last one counted, each given its job's name (a removed job's are skipped),
        // counted per name and minute in UTC. A transition another transaction holds (one not yet committed) is passed
        // over, and not counted once a higher id is: on PostgreSQL it is invisible, with the same outcome. A transition
        // whose minute is before its name's latest counts row is counted in that row, so the rows stay cumulative. Only
        // this transaction, under the lease's lock, writes the counts. Returns how many transitions the page held.
        _countRates = $"""
            DECLARE @page TABLE (id bigint NOT NULL PRIMARY KEY, at datetime2(7) NOT NULL, job_id bigint NOT NULL, reason int NOT NULL,
                from_state int NULL, to_state int NOT NULL);
            DECLARE @ended TABLE (name nvarchar(200) COLLATE {StoreSql.Binary} NULL, minute datetime2(7) NOT NULL, failed bit NOT NULL);
            DECLARE @placed TABLE (name nvarchar(200) COLLATE {StoreSql.Binary} NOT NULL, minute datetime2(7) NOT NULL,
                attempts bigint NOT NULL, failures bigint NOT NULL, PRIMARY KEY (name, minute));
            DECLARE @running TABLE (name nvarchar(200) COLLATE {StoreSql.Binary} NOT NULL, minute datetime2(7) NOT NULL,
                attempts bigint NOT NULL, failures bigint NOT NULL, PRIMARY KEY (name, minute));
            BEGIN TRY
                INSERT INTO @page (id, at, job_id, reason, from_state, to_state)
                SELECT TOP ({_ratePageSize}) t.id, t.at, t.job_id, t.reason, t.from_state, t.to_state
                FROM {s}.job_transitions AS t WITH (READPAST)
                WHERE t.id > (SELECT p.last_transition FROM {s}.notification_rate_progress AS p WHERE p.singleton = 1)
                ORDER BY t.id;

                INSERT INTO @ended (name, minute, failed)
                SELECT (SELECT j.name FROM {s}.jobs AS j WHERE j.id = g.job_id),
                    DATEADD(minute, DATEDIFF(minute, {StoreSql.TickZero}, g.at), {StoreSql.TickZero}),
                    CASE WHEN g.reason IN ({failedReasons}) THEN 1 ELSE 0 END
                FROM @page AS g
                WHERE g.reason IN ({failedReasons}) OR (g.from_state = {processing} AND g.to_state = {StoreSql.Number(JobState.Succeeded)});

                INSERT INTO @placed (name, minute, attempts, failures)
                SELECT e.name, CASE WHEN t.minute > e.minute THEN t.minute ELSE e.minute END, COUNT(*), SUM(CAST(e.failed AS bigint))
                FROM @ended AS e
                LEFT JOIN {s}.notification_rate_totals AS t ON t.name = e.name
                WHERE e.name IS NOT NULL
                GROUP BY e.name, CASE WHEN t.minute > e.minute THEN t.minute ELSE e.minute END;

                INSERT INTO @running (name, minute, attempts, failures)
                SELECT p.name, p.minute,
                    COALESCE(t.attempts, 0) + SUM(p.attempts) OVER (PARTITION BY p.name ORDER BY p.minute ROWS UNBOUNDED PRECEDING),
                    COALESCE(t.failures, 0) + SUM(p.failures) OVER (PARTITION BY p.name ORDER BY p.minute ROWS UNBOUNDED PRECEDING)
                FROM @placed AS p
                LEFT JOIN {s}.notification_rate_totals AS t ON t.name = p.name;

                UPDATE c SET attempts = r.attempts, failures = r.failures
                FROM {s}.notification_rate_counts AS c
                JOIN @running AS r ON r.name = c.name AND r.minute = c.minute;

                INSERT INTO {s}.notification_rate_counts (name, minute, attempts, failures)
                SELECT r.name, r.minute, r.attempts, r.failures
                FROM @running AS r
                WHERE NOT EXISTS (SELECT 1 FROM {s}.notification_rate_counts AS c WHERE c.name = r.name AND c.minute = r.minute);

                UPDATE t SET attempts = l.attempts, failures = l.failures, minute = l.minute
                FROM {s}.notification_rate_totals AS t
                JOIN @running AS l ON l.name = t.name
                WHERE l.minute = (SELECT MAX(r.minute) FROM @running AS r WHERE r.name = l.name);

                INSERT INTO {s}.notification_rate_totals (name, attempts, failures, minute)
                SELECT l.name, l.attempts, l.failures, l.minute
                FROM @running AS l
                WHERE l.minute = (SELECT MAX(r.minute) FROM @running AS r WHERE r.name = l.name)
                    AND NOT EXISTS (SELECT 1 FROM {s}.notification_rate_totals AS t WHERE t.name = l.name);

                UPDATE {s}.notification_rate_progress
                SET last_transition = (SELECT MAX(g.id) FROM @page AS g)
                WHERE singleton = 1 AND EXISTS (SELECT 1 FROM @page);
            END TRY
            BEGIN CATCH
                THROW;
            END CATCH;
            SELECT COUNT(*) FROM @page;
            """;

        // Per job name, the latest row older than the counts kept, by one seek, and at most RatePrunePerName rows below
        // it, deleted by their keys. The rest go at the next evaluation.
        _pruneRates = $"""
            {now}
            DECLARE @doomed TABLE (name nvarchar(200) COLLATE {StoreSql.Binary} NOT NULL, minute datetime2(7) NOT NULL, PRIMARY KEY (name, minute));
            BEGIN TRY
                INSERT INTO @doomed (name, minute)
                SELECT d.name, d.minute
                FROM {s}.notification_rate_totals AS t
                CROSS APPLY (
                    SELECT TOP (1) c.minute FROM {s}.notification_rate_counts AS c
                    WHERE c.name = t.name AND c.minute < {StoreSql.FromTicks($"@now_ticks - {NotificationRule.MaxDuration.Ticks}")}
                    ORDER BY c.minute DESC
                ) AS kept
                CROSS APPLY (
                    SELECT TOP ({_ratePrunePerName}) c.name, c.minute FROM {s}.notification_rate_counts AS c
                    WHERE c.name = t.name AND c.minute < kept.minute
                    ORDER BY c.minute
                ) AS d;

                DELETE k
                FROM {s}.notification_rate_counts AS k
                JOIN @doomed AS d ON d.name = k.name AND d.minute = k.minute;
            END TRY
            BEGIN CATCH
                THROW;
            END CATCH;
            """;

        // The ended attempts in the window are the totals less the latest counts at or before its start.
        _failingNames = Condition(s, now, $"""
            INSERT INTO @candidates (subject)
            SELECT t.name
            FROM {s}.notification_rate_totals AS t
            OUTER APPLY (
                SELECT TOP (1) k.attempts, k.failures
                FROM {s}.notification_rate_counts AS k
                WHERE k.name = t.name AND k.minute <= {StoreSql.FromTicks("@now_ticks - @window")}
                ORDER BY k.minute DESC
            ) AS b
            WHERE t.attempts > COALESCE(b.attempts, 0)
                AND CAST(t.failures - COALESCE(b.failures, 0) AS float) / (t.attempts - COALESCE(b.attempts, 0)) > @threshold;
            """);

        // The queues with a waiting job, one seek each, and of those the ones with more than the threshold's jobs, so a
        // count reads no more than the threshold's jobs, however deep the queue is.
        _deepQueues = Condition(s, now, $"""
            DECLARE @queue nvarchar(200) = (SELECT MIN(j.queue) FROM {s}.jobs AS j WITH (READPAST) WHERE j.state = {enqueued});
            WHILE @queue IS NOT NULL
            BEGIN
                IF (SELECT COUNT(*) FROM (
                        SELECT TOP (@depth + 1) d.id FROM {s}.jobs AS d WITH (READPAST) WHERE d.state = {enqueued} AND d.queue = @queue
                    ) AS q) > @depth
                    INSERT INTO @candidates (subject) VALUES (@queue);
                SET @queue = (SELECT MIN(j.queue) FROM {s}.jobs AS j WITH (READPAST) WHERE j.state = {enqueued} AND j.queue > @queue);
            END
            """);

        // A key is at its limit as a claim judges it, and one of the jobs it holds back, in a queue that is not paused, has
        // waited longer than the tolerance since it last entered Enqueued.
        string Waiting(string keyColumn, string key) => $"""
            EXISTS (
                SELECT 1 FROM {s}.jobs AS w WITH (READPAST)
                LEFT JOIN {s}.queues AS q ON q.name = w.queue
                WHERE w.state = {enqueued} AND w.{keyColumn} IS NOT NULL AND w.{keyColumn} = {key}
                    AND w.enqueued_at < {StoreSql.FromTicks("@now_ticks - @tolerance")} AND COALESCE(q.is_paused, 0) = 0)
            """;
        _starvedKeys = Condition(s, now, $"""
            IF (SELECT maintenance_on FROM {s}.store_state) = 0
                INSERT INTO @candidates (subject)
                SELECT f.[key]
                FROM (
                    SELECT p.concurrency_key AS [key]
                    FROM {s}.jobs AS p WITH (READPAST)
                    LEFT JOIN {s}.throttles AS t ON t.[key] = p.concurrency_key
                    WHERE p.state = {processing} AND p.concurrency_key IS NOT NULL
                    GROUP BY p.concurrency_key, t.concurrency_key_max
                    HAVING COUNT(*) >= COALESCE(t.concurrency_key_max, 1)
                ) AS f
                WHERE {Waiting("concurrency_key", "f.[key]")}
                UNION
                SELECT t.[key]
                FROM {s}.throttles AS t
                WHERE {StoreSql.RateExhausted(s, "t")} AND {Waiting("rate_limit_key", "t.[key]")};
            """);

        _lateRecurringJobs = Condition(s, now, $"""
            INSERT INTO @candidates (subject)
            SELECT r.name
            FROM {s}.recurring_jobs AS r
            WHERE r.state = {StoreSql.Number(RecurringJobState.Active)} AND r.next_run_at < {StoreSql.FromTicks("@now_ticks - @tolerance")}
            UNION
            SELECT o.name
            FROM {s}.recurring_occurrences AS o
            WHERE o.state = {StoreSql.Number(RecurringOccurrenceState.Waiting)} AND o.scheduled_for < {StoreSql.FromTicks("@now_ticks - @tolerance")};
            """);
    }

    /// <summary>Evaluates the rule in the caller's transaction, which holds the lease row's lock, for the lease holder <paramref name="node"/>.</summary>
    public async Task<NotificationEvaluationResult> EvaluateAsync(
        SqlConnection connection, SqlTransaction transaction, string node, NotificationEvaluation evaluation, CancellationToken ct)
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
                        run, version.Id, _failedAttempts, version.Events, "failure:", p => Add(p, "attempt", SqlDbType.Int, (int)rule.Threshold!.Value), ct)
                        .ConfigureAwait(false);
                    break;
                case NotificationTrigger.RecurringLate:
                    (version.Events, var moreMisses) = await FireEventsAsync(run, version.Id, _misses, version.Events, "miss:", null, ct).ConfigureAwait(false);
                    (version.Starts, var moreStarts) = await FireEventsAsync(
                        run, version.Id, _occurrenceStarts, version.Starts, "start:", p => Add(p, "tolerance", SqlDbType.BigInt, rule.Tolerance!.Value.Ticks), ct)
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
        await using var reader = await command.ExecuteReaderOrCancelAsync(ct).ConfigureAwait(false);
        if (!await reader.ReadOrCancelAsync(ct).ConfigureAwait(false))
        {
            return null;
        }

        return new StoredVersion
        {
            Id = reader.GetInt64(0),
            Events = (reader.GetInt64(1), reader.GetInt64(2)),
            Starts = (reader.GetInt64(3), reader.GetInt64(4)),
            NodesAt = ReadTime(reader, 5),
            NodesNode = reader.IsDBNull(6) ? null : reader.GetString(6),
        };
    }

    /// <returns>Whether this call recorded the version; false when another recorded it first.</returns>
    private async Task<bool> StartVersionAsync(Run run, CancellationToken ct)
    {
        await using var command = run.Command(_startVersion);
        AddVersionKey(command.Parameters, run.Evaluation.Rule);
        Add(command.Parameters, "lost_after", SqlDbType.BigInt, run.Evaluation.NodeLostAfter.Ticks);
        return await command.ExecuteNonQueryOrCancelAsync(ct).ConfigureAwait(false) == 1;
    }

    private async Task SaveVersionAsync(Run run, StoredVersion version, CancellationToken ct)
    {
        await using var command = run.Command(_saveVersion);
        var p = command.Parameters;
        Add(p, "id", SqlDbType.BigInt, version.Id);
        Add(p, "events_xact", SqlDbType.BigInt, version.Events.Xact);
        Add(p, "events_id", SqlDbType.BigInt, version.Events.Id);
        Add(p, "starts_xact", SqlDbType.BigInt, version.Starts.Xact);
        Add(p, "starts_id", SqlDbType.BigInt, version.Starts.Id);
        AddTime(p, "nodes_at", version.NodesAt);
        Add(p, "nodes_node", SqlDbType.NVarChar, version.NodesNode, JobTransition.MaxNodeLength);
        await command.ExecuteNonQueryOrCancelAsync(ct).ConfigureAwait(false);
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
        Run run, long versionId, string sql, (long Xact, long Id) after, string keyPrefix, Action<SqlParameterCollection>? addParameters, CancellationToken ct)
    {
        long horizon;
        var read = new List<(long Xact, long Id, string? Key, string? Subject)>();
        await using (var command = run.Command(sql))
        {
            Add(command.Parameters, "after_xact", SqlDbType.BigInt, after.Xact);
            Add(command.Parameters, "after_id", SqlDbType.BigInt, after.Id);
            Add(command.Parameters, "max_count", SqlDbType.Int, run.Evaluation.MaxFirings);
            addParameters?.Invoke(command.Parameters);
            await using var reader = await command.ExecuteReaderOrCancelAsync(ct).ConfigureAwait(false);
            await reader.ReadOrCancelAsync(ct).ConfigureAwait(false);
            horizon = reader.GetInt64(0);
            await reader.NextResultOrCancelAsync(ct).ConfigureAwait(false);
            while (await reader.ReadOrCancelAsync(ct).ConfigureAwait(false))
            {
                var fires = reader.GetBoolean(4);
                read.Add((
                    reader.GetInt64(0),
                    reader.GetInt64(1),
                    fires ? keyPrefix + reader.GetInt64(2).ToString(CultureInfo.InvariantCulture) : null,
                    fires ? reader.GetString(3) : null));
            }
        }

        // Rowversions are the database's own: rows copied into another database can find their positions ahead of every
        // rowversion there. The position is kept, so nothing is alerted twice, and that is logged, since the version
        // alerts nothing more until the counter passes it.
        if (horizon < after.Xact && _positionsAhead.TryAdd(versionId, true))
        {
            SqlServerLog.NotificationEventPositionsAhead(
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
        DateTimeOffset lostAt;
        var lost = new List<(string Node, DateTimeOffset At)>();
        await using (var command = run.Command(_lostNodes))
        {
            Add(command.Parameters, "lost_after", SqlDbType.BigInt, run.Evaluation.NodeLostAfter.Ticks);
            AddTime(command.Parameters, "after_at", version.NodesAt);
            Add(command.Parameters, "after_node", SqlDbType.NVarChar, version.NodesNode, JobTransition.MaxNodeLength);
            Add(command.Parameters, "max_count", SqlDbType.Int, run.Evaluation.MaxFirings);
            await using var reader = await command.ExecuteReaderOrCancelAsync(ct).ConfigureAwait(false);
            await reader.ReadOrCancelAsync(ct).ConfigureAwait(false);
            lostAt = ReadTime(reader, 0);
            await reader.NextResultOrCancelAsync(ct).ConfigureAwait(false);
            while (await reader.ReadOrCancelAsync(ct).ConfigureAwait(false))
            {
                lost.Add((reader.GetString(0), ReadTime(reader, 1)));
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
            Add(command.Parameters, "rule", SqlDbType.NVarChar, rule, NotificationRule.MaxNameLength);
            Add(command.Parameters, "events", SqlDbType.NVarChar, SqlServerJobStore.Json.Strings(events.ConvertAll(e => e.Key)), -1);
            await using var reader = await command.ExecuteReaderOrCancelAsync(ct).ConfigureAwait(false);
            while (await reader.ReadOrCancelAsync(ct).ConfigureAwait(false))
            {
                marked.Add(reader.GetString(0));
            }
        }

        var marks = new List<(string Key, long Delivery)>();
        foreach (var (key, subject) in events)
        {
            if (marked.Add(key))
            {
                marks.Add((key, (await FireAsync(run, subject, ct).ConfigureAwait(false)).Id));
            }
        }

        if (marks.Count == 0)
        {
            return;
        }

        await using var insert = run.Command(_insertMarks);
        Add(insert.Parameters, "rule", SqlDbType.NVarChar, rule, NotificationRule.MaxNameLength);
        Add(insert.Parameters, "marks", SqlDbType.NVarChar, SqlServerJobStore.Json.Write(writer =>
        {
            writer.WriteStartArray();
            foreach (var (key, delivery) in marks)
            {
                writer.WriteStartObject();
                writer.WriteString("e", key);
                writer.WriteNumber("d", delivery);
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
        }), -1);
        await insert.ExecuteNonQueryOrCancelAsync(ct).ConfigureAwait(false);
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
            Add(p, "rule", SqlDbType.NVarChar, rule.Name, NotificationRule.MaxNameLength);
            Add(p, "max_count", SqlDbType.Int, run.Evaluation.MaxFirings);
            switch (rule.Trigger)
            {
                case NotificationTrigger.FailureRate:
                    Add(p, "threshold", SqlDbType.Float, rule.Threshold!.Value);
                    Add(p, "window", SqlDbType.BigInt, rule.Window!.Value.Ticks);
                    break;
                case NotificationTrigger.QueueDepth:
                    Add(p, "depth", SqlDbType.BigInt, (long)rule.Threshold!.Value);
                    break;
                default:
                    Add(p, "tolerance", SqlDbType.BigInt, rule.Tolerance!.Value.Ticks);
                    break;
            }

            await using var reader = await command.ExecuteReaderOrCancelAsync(ct).ConfigureAwait(false);
            while (await reader.ReadOrCancelAsync(ct).ConfigureAwait(false))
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
            await command.ExecuteNonQueryOrCancelAsync(ct).ConfigureAwait(false);
        }

        var behind = true;
        for (var page = 0; page < _maxRatePages && behind; page++)
        {
            await using var command = run.Command(_countRates);
            behind = await command.ExecuteScalarOrCancelAsync(ct).ConfigureAwait(false) is int counted && counted == _ratePageSize;
        }

        if (behind && Interlocked.Exchange(ref _ratesBehind, 1) == 0)
        {
            SqlServerLog.NotificationRatesBehind(_logger, _schema, _maxRatePages * _ratePageSize);
        }
        else if (!behind && Interlocked.Exchange(ref _ratesBehind, 0) == 1)
        {
            SqlServerLog.NotificationRatesCaughtUp(_logger, _schema);
        }

        await using (var command = run.Command(_pruneRates))
        {
            await command.ExecuteNonQueryOrCancelAsync(ct).ConfigureAwait(false);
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
    /// A condition's batch: <paramref name="candidates"/> fills the table variable @candidates (subject) after
    /// <paramref name="now"/> declared <c>@now</c> and <c>@now_ticks</c>; of those, the subjects whose subject cooldown is
    /// not open and that the cap did not already suppress in the rule's open rule cooldown, in order, at most
    /// @max_count of them.
    /// </summary>
    private static string Condition(string s, string now, string candidates) => $"""
        {now}
        DECLARE @candidates TABLE (subject nvarchar(200) COLLATE {StoreSql.Binary} NOT NULL PRIMARY KEY);
        DECLARE @open_rule_cooldown bigint;
        {candidates}
        SELECT @open_rule_cooldown = c.id FROM ({SqlServerAlertsStore.OpenRuleCooldown(s, "@rule")}) AS c;
        SELECT TOP (@max_count) c.subject
        FROM @candidates AS c
        WHERE NOT {SqlServerAlertsStore.SubjectCooldownOpen(s, "@rule", "c.subject")}
            AND NOT EXISTS (
                SELECT 1 FROM {s}.notification_deliveries AS x
                WHERE x.is_capped = 1 AND x.rule_cooldown = @open_rule_cooldown AND {SqlServerAlertsStore.SameSubject("x", "c.subject")})
        ORDER BY c.subject;
        """;

    /// <summary>The version's key: its name, trigger, and threshold and tolerance, -1 for none.</summary>
    private static void AddVersionKey(SqlParameterCollection parameters, NotificationRule rule)
    {
        Add(parameters, "rule", SqlDbType.NVarChar, rule.Name, NotificationRule.MaxNameLength);
        Add(parameters, "trigger", SqlDbType.Int, (int)rule.Trigger);
        Add(parameters, "threshold", SqlDbType.Float, rule.Threshold ?? _noThreshold);
        Add(parameters, "tolerance_ticks", SqlDbType.BigInt, rule.Tolerance?.Ticks ?? -1L);
    }

    /// <summary>One evaluation in progress: its transaction, the lease holder, the rule and settings, and the deliveries it created.</summary>
    private sealed record Run(
        SqlConnection Connection, SqlTransaction Transaction, string Node, NotificationEvaluation Evaluation, List<NotificationDelivery> Deliveries)
    {
        public SqlCommand Command(string sql) => new(sql, Connection, Transaction);
    }

    /// <summary>A rule version as stored: how far it has read its events, its occurrences' starts and its lost nodes.</summary>
    private sealed class StoredVersion
    {
        public required long Id { get; init; }

        public required (long Xact, long Id) Events { get; set; }

        public required (long Xact, long Id) Starts { get; set; }

        public required DateTimeOffset NodesAt { get; set; }

        public string? NodesNode { get; set; }
    }
}
