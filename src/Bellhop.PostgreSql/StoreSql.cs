using System.Globalization;
using Bellhop.Jobs;
using Bellhop.Scheduling;
using Bellhop.Storage;
using Bellhop.Throttling;

namespace Bellhop.PostgreSql;

/// <summary>
/// The statements the PostgreSQL store runs, written once for its schema. Every one is a single atomic statement, or
/// runs inside the transaction its caller opens.
/// </summary>
/// <remarks>
/// <para>
/// States and reasons are written into the text as numbers, not passed as parameters: the partial indexes are declared
/// on literal states, and the planner uses one only when the query names the same literal.
/// </para>
/// <para>
/// The namespace is the parameter <c>@namespace</c>, which the store gives every command, so one text serves every
/// namespace. Jobs, batches, index entries, recurring jobs with their occurrences, outcomes and misses, nodes, their
/// samples, dashboard API keys and dashboard launches are read and written within it; queues, the maintenance pause and
/// throttles are the whole store's, so a queue's limit and a concurrency key's Max count the processing jobs of every
/// namespace.
/// </para>
/// </remarks>
internal sealed class StoreSql
{
    /// <summary>How many columns a job is read from: see <see cref="JobColumns"/>.</summary>
    public const int JobColumnCount = 34;

    /// <summary>How many columns a batch is read from, ahead of anything else in the row: see <see cref="BatchColumns"/>.</summary>
    public const int BatchColumnCount = 5;

    /// <summary>The latest time .NET represents, at PostgreSQL's microsecond precision.</summary>
    public const string MaxTime = "'9999-12-31 23:59:59.999999+00'::timestamptz";

    /// <summary>The earliest time .NET represents.</summary>
    public const string MinTime = "'0001-01-01 00:00:00+00'::timestamptz";

    /// <summary>
    /// Which database a connection is on: the database's oid, and the server's start time, which tells apart servers
    /// whose databases share an oid. It reads only a catalog every role can read and a public function, so it works on a
    /// database without Bellhop's schema and leaves a transaction it runs in usable. Both are read as integers (the start
    /// time in microseconds since the epoch), so neither the session's time zone and date style nor a type plugin on the
    /// application's connection changes the answer.
    /// </summary>
    public const string ReadDatabaseIdentity =
        "SELECT d.oid::bigint, (extract(epoch FROM pg_postmaster_start_time()) * 1000000)::bigint " +
        "FROM pg_database AS d WHERE d.datname = current_database()";

    /// <summary>
    /// The transaction-local setting a claim's lock statement turns on when it takes the limits lock. A custom setting
    /// left by an earlier transaction of the session reads as empty, never as on.
    /// </summary>
    private const string LimitsLockedSetting = "bellhop.limits_locked";

    private const string ThrottledSetting = "bellhop.throttled";

    /// <summary>The API key columns in the order <see cref="PostgreSqlJobStore"/> reads them.</summary>
    private const string ApiKeyColumns = "name, scope, key_hash, created_by, created_at, expires_at, state, dashboard";

    /// <summary>The node sample columns in the order <see cref="PostgreSqlJobStore"/> reads them.</summary>
    private const string NodeSampleColumns =
        "node, taken_at, cpu, working_set, gc_heap, thread_pool_queue, in_flight, concurrency, worker_utilisation";

    /// <summary>The launch columns in the order <see cref="PostgreSqlJobStore"/> reads them.</summary>
    private const string LaunchColumns = "id, kind, job_name, job_id, recurring_job_name, launched_by, launched_at";

    /// <summary>
    /// The clock the throttle rules judge by, a CTE named clock: the statement's time, and the same in microseconds since
    /// the epoch.
    /// </summary>
    public const string ThrottleClock = """
        clock AS (
            SELECT statement_timestamp() AS at, round(extract(epoch FROM statement_timestamp()) * 1000000)::bigint AS us
        )
        """;

    /// <summary>
    /// The throttle rules ClaimJob, ClaimJobById and the alerts all judge: a concurrency key is full while its processing
    /// jobs, <paramref name="count"/>, number its throttle row's Max, 1 when it has none.
    /// </summary>
    public static string KeyFull(string count, string throttle) => $"{count} >= coalesce({throttle}.concurrency_key_max, 1)";

    /// <summary>
    /// A rate-limit key's throttle row is exhausted while as many starts as its limit lie in its window, by the clock CTE
    /// (<see cref="ThrottleClock"/>). <paramref name="s"/> is the quoted schema.
    /// </summary>
    public static string RateExhausted(string s, string throttle) => $"""
        {throttle}.rate_limit IS NOT NULL
            AND (SELECT count(*) FROM {s}.throttle_starts AS st
                WHERE st.key = {throttle}.key AND st.started_at >= CASE WHEN {throttle}.sliding
                    THEN clock.at - ({throttle}.window_ticks / 10 - 1) * interval '1 microsecond'
                    ELSE timestamptz 'epoch' + (clock.us - clock.us % ({throttle}.window_ticks / 10)) * interval '1 microsecond' END
            ) >= {throttle}.rate_limit
        """;

    private readonly string _schema;

    public StoreSql(string schema)
    {
        var s = SchemaName.Quote(schema);
        _schema = s;
        var scheduled = Number(JobState.Scheduled);
        var enqueued = Number(JobState.Enqueued);
        var processing = Number(JobState.Processing);
        var succeeded = Number(JobState.Succeeded);
        var failed = Number(JobState.Failed);
        var deadLettered = Number(JobState.DeadLettered);
        var unroutable = Number(JobState.Unroutable);
        var cancelled = Number(JobState.Cancelled);
        var cancellable = string.Join(
            ", ", Number(JobState.Scheduled), enqueued, Number(JobState.Awaiting), failed, unroutable);
        var finished = string.Join(", ", succeeded, deadLettered, cancelled);
        var active = string.Join(", ", scheduled, enqueued, processing, failed, Number(JobState.Awaiting), unroutable);
        var nextEnqueueOrder = $"nextval('{s}.enqueue_order')";

        // Records the outcome of each occurrence's job that the source CTE moved into a finished state, replacing the
        // name's last one; of two jobs of one name in the same statement, the later occurrence's. Outcomes are kept by
        // name, unique across the store, so a name's outcome moves to the namespace that records the latest one; but
        // not while another namespace holds the name, whose outcome a late job of an occurrence the writing namespace
        // created before it removed the name must not replace.
        string OutcomeConflict =
            "ON CONFLICT (name) DO UPDATE SET kind = excluded.kind, occurrence_id = excluded.occurrence_id, " +
            "scheduled_for = excluded.scheduled_for, job_id = excluded.job_id, skip_reason = excluded.skip_reason, " +
            "at = excluded.at, namespace = excluded.namespace " +
            $"WHERE NOT EXISTS (SELECT 1 FROM {s}.recurring_jobs AS holder " +
            "WHERE holder.name = excluded.name AND holder.namespace <> excluded.namespace)";
        string RecordOutcomes(string source) => $"""
            {source}_outcome AS (
                INSERT INTO {s}.recurring_outcomes AS r (name, kind, occurrence_id, scheduled_for, job_id, skip_reason, at, namespace)
                SELECT DISTINCT ON (o.name) o.name,
                    CASE m.state WHEN {succeeded} THEN {Number(RecurringJobOutcomeKind.Succeeded)}
                        WHEN {deadLettered} THEN {Number(RecurringJobOutcomeKind.DeadLettered)}
                        ELSE {Number(RecurringJobOutcomeKind.Cancelled)} END,
                    o.id, o.scheduled_for, m.id, NULL::integer, now(), @namespace
                FROM {source} AS m
                JOIN {s}.recurring_occurrences AS o ON o.id = m.occurrence_id AND o.namespace = @namespace
                WHERE m.state IN ({finished})
                ORDER BY o.name, o.id DESC
                {OutcomeConflict}
            )
            """;

        // Files each job the source CTE created in the secondary index, in the same statement: under the tag index once
        // for each of its tags, and under the correlation-id index when it has an id. The source returns the job's id,
        // tags and correlation_id. The index names are constants of the code, never application data.
        string IndexCreated(string source) => $"""
            {source}_indexed AS (
                INSERT INTO {s}.job_index (index_name, value, job_id, namespace)
                SELECT '{IJobIndex.TagIndex}', t.tag, lpad(c.id::text, 19, '0'), @namespace
                FROM {source} AS c
                CROSS JOIN LATERAL unnest(c.tags) AS t(tag)
                UNION ALL
                SELECT '{IJobIndex.CorrelationIdIndex}', c.correlation_id, lpad(c.id::text, 19, '0'), @namespace
                FROM {source} AS c
                WHERE c.correlation_id IS NOT NULL
                ON CONFLICT DO NOTHING
            )
            """;

        // Called once for each row of the statement's result, so only a statement that made work available notifies;
        // PostgreSQL delivers one notification per transaction however many rows call it.
        const string Notify = "pg_notify(@channel, '')::text AS notified";

        StoreStateTable = $"{s}.store_state";
        RecurringJobsTable = $"{s}.recurring_jobs";

        StoredVersion = $"SELECT schema_version FROM {s}.store_state";

        // One row always: whether the time fits, then the job created, or the active job holding its key and whether
        // its scheduledAt moved. With neither, a create of the key that this statement could not see yet won the unique
        // index, and the caller runs the statement again. The update checks the holder's state again on the row's latest
        // version, so a holder read without a lock that has left Scheduled meanwhile is not moved. The delay is checked
        // against the room left from the clock before it is added, as a sum past PostgreSQL's range raises an error, which
        // would abort the application's transaction.
        string CreateJobStatement(string holderLock, string clock) => $"""
            WITH fits AS (
                SELECT @delay IS NULL OR @delay BETWEEN {MinTime} - {clock} AND {MaxTime} - {clock} AS ok
            ), due AS (
                SELECT CASE WHEN fits.ok THEN coalesce(@scheduled_at, {clock} + @delay) END AS at FROM fits
            ), holder AS (
                SELECT j.id, j.state
                FROM {s}.jobs AS j
                WHERE @unique_key IS NOT NULL AND j.unique_key = @unique_key AND j.namespace = @namespace AND j.state IN ({active})
                {holderLock}
            ), rescheduled AS (
                UPDATE {s}.jobs AS j
                SET scheduled_at = due.at
                FROM holder, due, fits
                WHERE j.id = holder.id AND holder.state = {scheduled} AND j.state = {scheduled} AND @replace_schedule
                    AND due.at IS NOT NULL AND fits.ok
                RETURNING j.id
            ), job AS (
                INSERT INTO {s}.jobs (name, queue, priority, state, payload, created_at, scheduled_at, enqueued_at,
                    enqueue_order, max_attempts, retry_delay_ticks, timeout_ticks, parent_id, trace_parent, trace_state, unique_key,
                    concurrency_key, rate_limit_key, long_running, tags, correlation_id, parameters, namespace)
                SELECT @name, @queue, @priority,
                    CASE WHEN due.at > {clock} THEN {scheduled} ELSE {enqueued} END,
                    @payload, {clock}, due.at,
                    CASE WHEN due.at > {clock} THEN NULL ELSE {clock} END,
                    CASE WHEN due.at > {clock} THEN NULL ELSE {nextEnqueueOrder} END,
                    @max_attempts, @retry_delay_ticks, @timeout_ticks, @parent_id, @trace_parent, @trace_state, @unique_key,
                    @concurrency_key, @rate_limit_key, @long_running, @tags, @correlation_id,
                    jsonb_object(@parameter_keys, @parameter_values), @namespace
                FROM due, fits
                WHERE fits.ok AND NOT EXISTS (SELECT 1 FROM holder)
                ON CONFLICT DO NOTHING
                RETURNING id, state, tags, correlation_id
            ), recorded AS (
                INSERT INTO {s}.job_transitions (job_id, from_state, to_state, at, node, reason)
                SELECT id, NULL, state, {clock}, @node, {Number(JobTransitionReason.Created)} FROM job
            ), {IndexCreated("job")}
            SELECT fits.ok, job.id, holder.id, rescheduled.id IS NOT NULL,
                CASE WHEN job.state = {enqueued} THEN pg_notify(@channel, '')::text END AS notified
            FROM fits
            LEFT JOIN job ON true
            LEFT JOIN holder ON true
            LEFT JOIN rescheduled ON true
            """;

        CreateJob = CreateJobStatement("FOR UPDATE", "now()");

        // In the application's transaction a row lock would last until the application commits, keeping workers from
        // renewing, finishing or cancelling the holder all that time, so the holder is read without one. now() is that
        // transaction's start, which may be long past, so the statement's own time is used.
        CreateJobInTransaction = CreateJobStatement(string.Empty, "statement_timestamp()");

        // One row per job, in the call's order: the job created, or the active job holding its key. When a job under the
        // Error policy has a holder, nothing is written and every row names the first such job and its holder. A create
        // of a key that this statement could not see yet fails the whole statement on the unique index, and the caller
        // runs it again. Ids and enqueue orders are drawn in the call's order, so both follow it whatever order the rows
        // are written or returned in. Holders are locked, and keyed rows inserted, in key order (after the rows without a
        // key, which wait on nothing), so two calls sharing keys take their locks in one order and do not deadlock each
        // other. Each job's retry delays, tags and parameters are its slices of flat arrays; the slices' colons are spaced,
        // as Npgsql would read ":retry_to" as a parameter. A job with no tags or parameters has an empty slice.
        CreateJobs = $"""
            WITH input AS (
                SELECT *
                FROM unnest(@names, @queues, @priorities, @payloads, @max_attempts, @retry_from, @retry_to, @timeout_ticks,
                    @parent_ids, @trace_parents, @trace_states, @unique_keys, @rejects_duplicate, @concurrency_keys,
                    @rate_limit_keys, @long_runnings, @tag_from, @tag_to, @correlation_ids, @parameter_from, @parameter_to)
                    WITH ORDINALITY AS i(name, queue, priority, payload, max_attempts, retry_from, retry_to, timeout_ticks,
                        parent_id, trace_parent, trace_state, unique_key, rejects_duplicate, concurrency_key, rate_limit_key,
                        long_running, tag_from, tag_to, correlation_id, parameter_from, parameter_to, ord)
            ), ids AS (
                SELECT pg_get_serial_sequence('{s}.jobs', 'id')::regclass AS sequence
            ), holder AS (
                SELECT j.id, j.unique_key
                FROM {s}.jobs AS j
                WHERE j.unique_key = ANY(@unique_keys) AND j.namespace = @namespace AND j.state IN ({active})
                ORDER BY j.unique_key
                FOR UPDATE
            ), held AS (
                SELECT i.ord, i.rejects_duplicate, holder.id AS holder_id
                FROM input AS i
                JOIN holder ON holder.unique_key = i.unique_key
            ), refused AS (
                SELECT ord, holder_id FROM held WHERE rejects_duplicate ORDER BY ord LIMIT 1
            ), planned AS (
                SELECT i.*, nextval((SELECT sequence FROM ids)) AS id, {nextEnqueueOrder} AS enqueue_order
                FROM input AS i
                WHERE NOT EXISTS (SELECT 1 FROM refused) AND NOT EXISTS (SELECT 1 FROM held WHERE held.ord = i.ord)
                ORDER BY i.ord
            ), job AS (
                INSERT INTO {s}.jobs (id, name, queue, priority, state, payload, created_at, enqueued_at, enqueue_order,
                    max_attempts, retry_delay_ticks, timeout_ticks, parent_id, trace_parent, trace_state, unique_key,
                    concurrency_key, rate_limit_key, long_running, tags, correlation_id, parameters, namespace)
                OVERRIDING SYSTEM VALUE
                SELECT id, name, queue, priority, {enqueued}, payload, now(), now(), enqueue_order,
                    max_attempts, (@retry_delay_ticks::bigint[])[retry_from : retry_to], timeout_ticks, parent_id, trace_parent,
                    trace_state, unique_key, concurrency_key, rate_limit_key, long_running,
                    (@tags::text[])[tag_from : tag_to], correlation_id,
                    jsonb_object((@parameter_keys::text[])[parameter_from : parameter_to],
                        (@parameter_values::text[])[parameter_from : parameter_to]),
                    @namespace
                FROM planned
                ORDER BY unique_key COLLATE "C" NULLS FIRST, id
                RETURNING id, tags, correlation_id
            ), recorded AS (
                INSERT INTO {s}.job_transitions (job_id, from_state, to_state, at, node, reason)
                SELECT id, NULL, {enqueued}, now(), @node, {Number(JobTransitionReason.Created)} FROM job
            ), {IndexCreated("job")}
            SELECT planned.id, held.holder_id, refused.ord, refused.holder_id,
                CASE WHEN i.ord = 1 AND EXISTS (SELECT 1 FROM planned) THEN pg_notify(@channel, '')::text END AS notified
            FROM input AS i
            LEFT JOIN planned ON planned.ord = i.ord
            LEFT JOIN held ON held.ord = i.ord
            LEFT JOIN refused ON true
            ORDER BY i.ord
            """;

        GetJob = $"SELECT {JobColumns("j")} FROM {s}.jobs AS j WHERE j.id = @id AND j.namespace = @namespace";

        // One row per job moved, then a last row with a null id that carries the time until the next due job, so it comes
        // back when nothing moved. Each seek goes through the partial index of its state, bounded by the look-ahead, as
        // the index does not lead with the namespace.
        PromoteDueJobs = $"""
            WITH due AS (
                SELECT id, state, CASE WHEN state = {scheduled} THEN scheduled_at ELSE retry_at END AS due_at
                FROM {s}.jobs
                WHERE ((state = {scheduled} AND scheduled_at <= now()) OR (state = {failed} AND retry_at <= now()))
                    AND namespace = @namespace
                ORDER BY due_at, id
                LIMIT @max_count
                FOR UPDATE SKIP LOCKED
            ), moved AS (
                UPDATE {s}.jobs AS j
                SET state = {enqueued}, retry_at = NULL, enqueued_at = now(), enqueue_order = {nextEnqueueOrder}
                FROM due
                WHERE j.id = due.id
                RETURNING j.id, due.state AS from_state, due.due_at
            ), recorded AS (
                INSERT INTO {s}.job_transitions (job_id, from_state, to_state, at, node, reason)
                SELECT id, from_state, {enqueued}, now(), @node, {Number(JobTransitionReason.Promoted)} FROM moved
            ), next_due AS (
                SELECT least(
                    (SELECT scheduled_at FROM {s}.jobs
                        WHERE state = {scheduled} AND scheduled_at > now() AND scheduled_at <= least(now() + @look_ahead, {MaxTime})
                            AND namespace = @namespace
                        ORDER BY scheduled_at LIMIT 1),
                    (SELECT retry_at FROM {s}.jobs
                        WHERE state = {failed} AND retry_at > now() AND retry_at <= least(now() + @look_ahead, {MaxTime})
                            AND namespace = @namespace
                        ORDER BY retry_at LIMIT 1)) - now() AS next_due_in
            )
            SELECT id, CASE WHEN id IS NOT NULL THEN pg_notify(@channel, '')::text END AS notified, next_due_in
            FROM (
                SELECT id, due_at, NULL::interval AS next_due_in FROM moved
                UNION ALL
                SELECT NULL, NULL, next_due_in FROM next_due
            ) AS result
            ORDER BY due_at, id
            """;

        TakeControlsShared = "SELECT pg_advisory_xact_lock_shared(@controls_key)";

        TakeControlsExclusive = "SELECT pg_advisory_xact_lock(@controls_key)";

        // Taken while a queue of the claim has a concurrency limit, or a job of its names with a throttle key waits in one,
        // so two claims never both count the same slot, key or rate free. Taking it is recorded in the transaction:
        // ClaimJob, a later statement, claims a job with a throttle key only then, so a job enqueued after this check is
        // never claimed without the lock, while claims of jobs without keys stay unserialized. Whether such a job waits
        // is recorded too, and returned in the row that comes back when the lock was taken: ClaimUnthrottledJob then
        // claims nothing, and the store claims again with ClaimJob. Only the claim's namespace's jobs are looked for, as
        // only they can be claimed; the lock itself, and what it guards, is the whole store's.
        TakeConcurrencyLimitsIfLimited = $"""
            SELECT pg_advisory_xact_lock(@limits_key), set_config('{LimitsLockedSetting}', 'on', true),
                set_config('{ThrottledSetting}', CASE WHEN waiting.throttled THEN 'on' ELSE 'off' END, true) = 'on'
            FROM (
                SELECT EXISTS (
                    SELECT 1 FROM {s}.jobs
                    WHERE state = {enqueued} AND (concurrency_key IS NOT NULL OR rate_limit_key IS NOT NULL)
                        AND queue = ANY(@queues) AND name = ANY(@names) AND namespace = @namespace
                ) AS throttled
            ) AS waiting
            WHERE waiting.throttled OR EXISTS (
                SELECT 1 FROM {s}.queues
                WHERE name = ANY(@queues) AND concurrency_limit IS NOT NULL AND NOT is_paused
            )
            """;

        // Claims the candidate, if any. One row always comes back: whether the lease fits, then the claimed job or nulls,
        // then the trailing columns, which may read "claimed" and the candidate's CTEs. The statements of afterClaim, CTEs
        // that follow the claim's own, read the claimed job from "claimed".
        string ClaimCandidate(string candidate, string afterClaim = "", string trailing = "") => $"""
            WITH {candidate}, claimed AS (
                UPDATE {s}.jobs AS j
                SET state = {processing}, attempt = j.attempt + 1, lease_owner = @node,
                    lease_token = lpad(nextval('{s}.lease_tokens')::text, 19, '0'), lease_expires_at = now() + @lease
                FROM candidate
                WHERE j.id = candidate.id AND now() + @lease <= {MaxTime}
                RETURNING {JobColumns("j")}, greatest(now() - coalesce(j.enqueued_at, now()), interval '0') AS waited
            ), recorded AS (
                INSERT INTO {s}.job_transitions (job_id, from_state, to_state, at, node, reason, lease_token)
                SELECT id, {enqueued}, {processing}, now(), @node, {Number(JobTransitionReason.Claimed)}, lease_token FROM claimed
            ){afterClaim}
            SELECT now() + @lease <= {MaxTime} AS fits, claimed.*{trailing}
            FROM (SELECT 1) AS one LEFT JOIN claimed ON true
            """;

        // One cheap indexed read for an idle node: whether any job of the claim's names waits in its queues at all.
        HasClaimableJob = $"""
            SELECT EXISTS (
                SELECT 1 FROM {s}.jobs
                WHERE state = {enqueued} AND queue = ANY(@queues) AND namespace = @namespace AND name = ANY(@names)
            )
            """;

        // The queues are judged once each, before any job: a paused queue, or one with as many jobs processing as its
        // limit, admits no claim. A queue's limit and a concurrency key's Max count the processing jobs of every
        // namespace, as queues and throttles are the whole store's; only the candidates are the claim's namespace's.
        // The throttles are judged once per claim too, each set built only when a job needs it:
        // the concurrency keys with as many jobs processing as their Max, the rate-limit keys with as many starts in
        // their window as their limit, and the node's processing LongRunning jobs. A job they hold back is skipped,
        // and one with a throttle key is claimed only under the limits lock (TakeConcurrencyLimitsIfLimited). Windows
        // are judged, and starts recorded, at the statement's time, not the transaction's: the statement runs after
        // the lock, so the claims it serializes record their starts in the order they were made. A start at or after
        // a window's start counts, with no upper bound. The microseconds since the epoch are rounded from extract's
        // value, which is a double before PostgreSQL 14, close enough to round to the exact count.
        //
        // The queues are tried in the claim's order, each by one ordered seek of its waiting jobs: no index gives an
        // order led by the queue's position, so a single ORDER BY would read and sort the first queue's whole backlog.
        // The queues come sorted into the lateral join, so the LIMIT stops at the first queue with a job to lock, and
        // no job of a later queue is locked.
        var limitsLocked = $"coalesce(current_setting('{LimitsLockedSetting}', true), '') = 'on'";

        // A claimed job whose rate-limit key has a rate limit records a start, and the key keeps its latest rate_limit
        // starts. The delete cannot see the new start, which shares its snapshot, so it keeps one fewer.
        var recordStart = $"""
            , started AS (
                INSERT INTO {s}.throttle_starts (key, started_at)
                SELECT t.key, statement_timestamp()
                FROM claimed
                JOIN {s}.throttles AS t ON t.key = claimed.rate_limit_key AND t.rate_limit IS NOT NULL
            ), prune_edge AS MATERIALIZED (
                SELECT t.key, t.rate_limit, edge.started_at, edge.id
                FROM claimed
                JOIN {s}.throttles AS t ON t.key = claimed.rate_limit_key AND t.rate_limit IS NOT NULL
                LEFT JOIN LATERAL (
                    SELECT k.started_at, k.id FROM {s}.throttle_starts AS k
                    WHERE k.key = t.key
                    ORDER BY k.started_at DESC, k.id DESC
                    OFFSET greatest(t.rate_limit - 2, 0) LIMIT 1) AS edge ON true
            ), pruned AS (
                DELETE FROM {s}.throttle_starts AS st
                USING prune_edge AS e
                WHERE st.key = e.key AND (e.rate_limit = 1 OR (st.started_at, st.id) < (e.started_at, e.id))
            )
            """;

        // The claim of a node without a LongRunning limit while no job with a throttle key waits in its queues: the
        // queue guards and order of ClaimJob without its throttle sets, so it costs no more than a claim did before
        // throttles. It never claims a job with a throttle key, and claims nothing once the limits statement found one
        // waiting.
        ClaimUnthrottledJob = ClaimCandidate($"""
            admitted AS (
                SELECT q.name, q.position
                FROM unnest(@queues) WITH ORDINALITY AS q(name, position)
                LEFT JOIN {s}.queues AS c ON c.name = q.name
                WHERE NOT (SELECT maintenance_on FROM {s}.store_state)
                    AND coalesce(current_setting('{ThrottledSetting}', true), '') <> 'on'
                    AND (c.name IS NULL OR (NOT c.is_paused AND (c.concurrency_limit IS NULL
                        OR (SELECT count(*) FROM {s}.jobs AS p WHERE p.state = {processing} AND p.queue = q.name) < c.concurrency_limit)))
            ), candidate AS (
                SELECT pick.id
                FROM (SELECT name, position FROM admitted ORDER BY position) AS a
                CROSS JOIN LATERAL (
                    SELECT j.id
                    FROM {s}.jobs AS j
                    WHERE j.queue = a.name AND j.state = {enqueued} AND j.namespace = @namespace AND j.name = ANY(@names)
                        AND j.concurrency_key IS NULL AND j.rate_limit_key IS NULL
                    ORDER BY j.priority DESC, j.enqueue_order
                    LIMIT 1
                    FOR UPDATE OF j SKIP LOCKED
                ) AS pick
                ORDER BY a.position
                LIMIT 1
            )
            """);

        ClaimJob = ClaimCandidate(
            $"""
            admitted AS (
                SELECT q.name, q.position
                FROM unnest(@queues) WITH ORDINALITY AS q(name, position)
                LEFT JOIN {s}.queues AS c ON c.name = q.name
                WHERE NOT (SELECT maintenance_on FROM {s}.store_state)
                    AND (c.name IS NULL OR (NOT c.is_paused AND (c.concurrency_limit IS NULL
                        OR (SELECT count(*) FROM {s}.jobs AS p WHERE p.state = {processing} AND p.queue = q.name) < c.concurrency_limit)))
            ), {ThrottleClock}, full_keys AS MATERIALIZED (
                SELECT p.concurrency_key AS key
                FROM {s}.jobs AS p
                LEFT JOIN {s}.throttles AS t ON t.key = p.concurrency_key
                WHERE p.state = {processing} AND p.concurrency_key IS NOT NULL
                GROUP BY p.concurrency_key, t.concurrency_key_max
                HAVING {KeyFull("count(*)", "t")}
            ), exhausted_keys AS MATERIALIZED (
                SELECT t.key
                FROM {s}.throttles AS t, clock
                WHERE {RateExhausted(s, "t")}
            ), long_running AS MATERIALIZED (
                SELECT count(*) AS held
                FROM {s}.jobs AS p
                WHERE p.state = {processing} AND p.long_running AND p.lease_owner = @node
            ), candidate AS (
                SELECT pick.id
                FROM (SELECT name, position FROM admitted ORDER BY position) AS a
                CROSS JOIN LATERAL (
                    SELECT j.id
                    FROM {s}.jobs AS j
                    WHERE j.queue = a.name AND j.state = {enqueued} AND j.namespace = @namespace AND j.name = ANY(@names)
                        AND (j.concurrency_key IS NULL OR ({limitsLocked} AND j.concurrency_key NOT IN (SELECT key FROM full_keys)))
                        AND (j.rate_limit_key IS NULL OR ({limitsLocked} AND j.rate_limit_key NOT IN (SELECT key FROM exhausted_keys)))
                        AND (NOT j.long_running OR @long_running_limit IS NULL OR (SELECT held FROM long_running) < @long_running_limit)
                    ORDER BY j.priority DESC, j.enqueue_order
                    LIMIT 1
                    FOR UPDATE OF j SKIP LOCKED
                ) AS pick
                ORDER BY a.position
                LIMIT 1
            )
            """,
            afterClaim: recordStart);

        // Taken while the job's queue has a concurrency limit, or the job has a concurrency or rate-limit key, for the
        // reason TakeConcurrencyLimitsIfLimited is. A job's keys and queue never change, so whether it needs the lock
        // does not depend on its state, which may change before the claim reads it.
        TakeConcurrencyLimitsIfLimitedForJob = $"""
            SELECT pg_advisory_xact_lock(@limits_key)
            WHERE EXISTS (
                SELECT 1 FROM {s}.jobs AS j LEFT JOIN {s}.queues AS q ON q.name = j.queue
                WHERE j.id = @id AND j.namespace = @namespace AND (j.concurrency_key IS NOT NULL OR j.rate_limit_key IS NOT NULL
                    OR (q.concurrency_limit IS NOT NULL AND NOT q.is_paused))
            )
            """;

        // The job is judged, without a lock, as ClaimJob judges a candidate, and the first refusal that holds is
        // returned in the trailing outcome column; only a job no refusal holds back is locked and claimed. A job that the
        // judgement admits but the lock does not take, as another session holds it or it left Enqueued meanwhile, is
        // NotEnqueued. The judgement is read twice, so it is materialized once.
        ClaimJobById = ClaimCandidate(
            $"""
            {ThrottleClock}, judged AS MATERIALIZED (
                SELECT CASE
                    WHEN j.state IS DISTINCT FROM {enqueued} THEN {Number(JobClaimByIdOutcome.NotEnqueued)}
                    WHEN (SELECT maintenance_on FROM {s}.store_state) OR NOT (c.name IS NULL OR (NOT c.is_paused AND (c.concurrency_limit IS NULL
                        OR (SELECT count(*) FROM {s}.jobs AS p WHERE p.state = {processing} AND p.queue = j.queue) < c.concurrency_limit)))
                        THEN {Number(JobClaimByIdOutcome.ProcessingControls)}
                    WHEN j.concurrency_key IS NOT NULL AND {KeyFull(
                        $"(SELECT count(*) FROM {s}.jobs AS p WHERE p.state = {processing} AND p.concurrency_key = j.concurrency_key)", "k")}
                        THEN {Number(JobClaimByIdOutcome.ConcurrencyKeyHeld)}
                    WHEN r.key IS NOT NULL AND {RateExhausted(s, "r")} THEN {Number(JobClaimByIdOutcome.RateLimitReached)}
                    ELSE {Number(JobClaimByIdOutcome.Claimed)} END AS outcome
                FROM clock
                LEFT JOIN {s}.jobs AS j ON j.id = @id AND j.namespace = @namespace
                LEFT JOIN {s}.queues AS c ON c.name = j.queue
                LEFT JOIN {s}.throttles AS k ON k.key = j.concurrency_key
                LEFT JOIN {s}.throttles AS r ON r.key = j.rate_limit_key
            ), candidate AS (
                SELECT j.id
                FROM {s}.jobs AS j, judged
                WHERE j.id = @id AND j.namespace = @namespace AND j.state = {enqueued} AND judged.outcome = {Number(JobClaimByIdOutcome.Claimed)}
                FOR UPDATE OF j SKIP LOCKED
            )
            """,
            afterClaim: recordStart,
            trailing: $"""
                , CASE WHEN claimed.id IS NOT NULL THEN {Number(JobClaimByIdOutcome.Claimed)}
                    ELSE coalesce(nullif((SELECT outcome FROM judged), {Number(JobClaimByIdOutcome.Claimed)}), {Number(JobClaimByIdOutcome.NotEnqueued)})
                    END AS outcome
                """);

        RenewLease = $"""
            WITH renewed AS (
                UPDATE {s}.jobs
                SET lease_expires_at = greatest(lease_expires_at, now() + @lease)
                WHERE id = @id AND namespace = @namespace AND state = {processing} AND lease_token = @lease_token AND now() + @lease <= {MaxTime}
                RETURNING lease_expires_at
            )
            SELECT now() + @lease <= {MaxTime} AS fits, renewed.lease_expires_at
            FROM (SELECT 1) AS one LEFT JOIN renewed ON true
            """;

        // The result is written only with one, so a success without a result leaves the stored one: only a requeue,
        // which clears it, lets a job succeed again.
        string MarkSucceeded(string result) => $"""
            WITH done AS (
                UPDATE {s}.jobs
                SET state = {succeeded}, parameters = coalesce(jsonb_object(@parameter_keys, @parameter_values), parameters),
                    lease_owner = NULL, lease_token = NULL, lease_expires_at = NULL{result}
                WHERE id = @id AND namespace = @namespace AND state = {processing} AND lease_token = @lease_token
                RETURNING id, state, occurrence_id
            ), {RecordOutcomes("done")}
            INSERT INTO {s}.job_transitions (job_id, from_state, to_state, at, node, reason)
            SELECT id, {processing}, {succeeded}, now(), @node, {Number(JobTransitionReason.Succeeded)} FROM done
            RETURNING job_id
            """;

        MarkJobSucceeded = MarkSucceeded(string.Empty);

        MarkJobSucceededWithResult = MarkSucceeded(", result = @result, result_size = @result_size");

        // One row for a job, with nulls when it has no result; none for an unknown id.
        GetJobResult = $"SELECT result, result_size FROM {s}.jobs WHERE id = @id AND namespace = @namespace";

        // One row always: whether retryAt fits, then the job's id when it was marked.
        MarkJobFailed = $"""
            WITH done AS (
                UPDATE {s}.jobs
                SET state = CASE WHEN @retry_delay IS NULL THEN {deadLettered} ELSE {failed} END,
                    retry_at = now() + @retry_delay,
                    parameters = coalesce(jsonb_object(@parameter_keys, @parameter_values), parameters),
                    lease_owner = NULL, lease_token = NULL, lease_expires_at = NULL
                WHERE id = @id AND namespace = @namespace AND state = {processing} AND lease_token = @lease_token
                    AND (@retry_delay IS NULL OR now() + @retry_delay <= {MaxTime})
                    AND NOT (cancel_requested AND (@retry_delay IS NOT NULL OR @reason = {Number(JobTransitionReason.Timeout)}))
                RETURNING id, state, occurrence_id, attempt
            ), {RecordOutcomes("done")}, recorded AS (
                INSERT INTO {s}.job_transitions (job_id, from_state, to_state, at, node, reason, exception_type, message, stack_trace, attempt)
                SELECT id, {processing}, state, now(), @node, @reason, @exception_type, @message, @stack_trace, attempt FROM done
            )
            SELECT @retry_delay IS NULL OR now() + @retry_delay <= {MaxTime} AS fits, done.id
            FROM (SELECT 1) AS one LEFT JOIN done ON true
            """;

        // No row means no such job: creating a job records its first transition in the same statement.
        GetJobHistory = $"""
            SELECT t.from_state, t.to_state, t.at, t.node, t.reason, t.exception_type, t.message, t.stack_trace, t.detachment
            FROM {s}.jobs AS j
            JOIN {s}.job_transitions AS t ON t.job_id = j.id
            WHERE j.id = @id AND j.namespace = @namespace
            ORDER BY t.id
            """;

        RecoverExpiredLeases = $"""
            WITH expired AS (
                SELECT id, lease_expires_at
                FROM {s}.jobs
                WHERE state = {processing} AND lease_expires_at < now() AND namespace = @namespace
                ORDER BY lease_expires_at, id
                LIMIT @max_count
                FOR UPDATE SKIP LOCKED
            ), moved AS (
                UPDATE {s}.jobs AS j
                SET state = CASE
                        WHEN j.attempt >= j.max_attempts THEN {deadLettered}
                        WHEN j.cancel_requested THEN {cancelled}
                        ELSE {enqueued} END,
                    lease_owner = NULL, lease_token = NULL, lease_expires_at = NULL,
                    enqueued_at = CASE WHEN j.attempt < j.max_attempts AND NOT j.cancel_requested THEN now() ELSE j.enqueued_at END,
                    enqueue_order = CASE WHEN j.attempt < j.max_attempts AND NOT j.cancel_requested THEN {nextEnqueueOrder} ELSE j.enqueue_order END
                FROM expired
                WHERE j.id = expired.id
                RETURNING {JobColumns("j")}, expired.lease_expires_at AS expired_at
            ), recorded AS (
                INSERT INTO {s}.job_transitions (job_id, from_state, to_state, at, node, reason)
                SELECT id, {processing}, state, now(), @node, {Number(JobTransitionReason.Interrupted)} FROM moved
            ), {RecordOutcomes("moved")}
            SELECT moved.*, CASE WHEN moved.state = {enqueued} THEN pg_notify(@channel, '')::text END AS notified
            FROM moved ORDER BY expired_at, id
            """;

        ReleaseJob = $"""
            WITH released AS (
                UPDATE {s}.jobs
                SET state = {enqueued}, attempt = attempt - 1, lease_owner = NULL, lease_token = NULL, lease_expires_at = NULL,
                    enqueued_at = now(), enqueue_order = {nextEnqueueOrder}
                WHERE id = @id AND namespace = @namespace AND state = {processing} AND lease_token = @lease_token AND NOT cancel_requested
                RETURNING id
            )
            INSERT INTO {s}.job_transitions (job_id, from_state, to_state, at, node, reason)
            SELECT id, {processing}, {enqueued}, now(), @node, {Number(JobTransitionReason.Shutdown)} FROM released
            RETURNING {Notify}
            """;

        // The row is locked first, so a claim, promotion or recovery of the job either commits before and is seen, or
        // waits. One UPDATE either cancels the job or records the request; an unchanged job is returned as the lock read
        // it, which is its latest version, unlike the statement's snapshot. With @only_state, a job in any other state is
        // left as it is, as a superseding start cancels only a job still Unroutable.
        CancelJob = $"""
            WITH target AS (
                SELECT {JobColumns("j")}, j.state AS from_state, j.cancel_requested AS was_requested
                FROM {s}.jobs AS j
                WHERE j.id = @id AND j.namespace = @namespace
                FOR UPDATE
            ), changed AS (
                UPDATE {s}.jobs AS j
                SET state = CASE WHEN target.from_state = {processing} THEN {processing} ELSE {cancelled} END,
                    cancel_requested = j.cancel_requested OR target.from_state = {processing},
                    retry_at = CASE WHEN target.from_state = {processing} THEN j.retry_at ELSE NULL END
                FROM target
                WHERE j.id = target.id AND (@only_state IS NULL OR target.from_state = @only_state)
                    AND (target.from_state IN ({cancellable}) OR (target.from_state = {processing} AND NOT target.was_requested))
                RETURNING {JobColumns("j")}, target.from_state
            ), recorded AS (
                INSERT INTO {s}.job_transitions (job_id, from_state, to_state, at, node, reason)
                SELECT id, from_state, {cancelled}, now(), @node, @reason
                FROM changed WHERE from_state <> {processing}
            ), {RecordOutcomes("changed")}
            SELECT true AS changed, changed.* FROM changed
            UNION ALL
            SELECT false, {JobColumns("target")}, target.from_state
            FROM target
            WHERE NOT EXISTS (SELECT 1 FROM changed)
            """;

        GetCancellationRequests = $"""
            SELECT id FROM {s}.jobs
            WHERE state = {processing} AND lease_owner = @node AND cancel_requested AND namespace = @namespace
            ORDER BY id
            """;

        MarkJobCancelled = $"""
            WITH done AS (
                UPDATE {s}.jobs
                SET state = {cancelled}, parameters = coalesce(jsonb_object(@parameter_keys, @parameter_values), parameters),
                    lease_owner = NULL, lease_token = NULL, lease_expires_at = NULL
                WHERE id = @id AND namespace = @namespace AND state = {processing} AND lease_token = @lease_token AND cancel_requested
                RETURNING id, state, occurrence_id
            ), {RecordOutcomes("done")}
            INSERT INTO {s}.job_transitions (job_id, from_state, to_state, at, node, reason, exception_type, message, stack_trace)
            SELECT id, {processing}, {cancelled}, now(), @node, {Number(JobTransitionReason.Cancelled)}, @exception_type, @message, @stack_trace
            FROM done
            RETURNING job_id
            """;

        RecordDetachment = $"""
            UPDATE {s}.job_transitions
            SET detachment = coalesce(detachment, @detachment)
            WHERE job_id = @id AND reason = {Number(JobTransitionReason.Claimed)} AND lease_token = @lease_token
                AND EXISTS (SELECT 1 FROM {s}.jobs AS j WHERE j.id = @id AND j.namespace = @namespace)
            """;

        // Locked first, as CancelJob is, so a racing requeue, delete or cancel either commits before and is seen, or
        // waits. A job whose key another active job holds is refused with the holder's id. A holder this statement cannot
        // see yet makes the UPDATE fail on the unique index instead, and the caller runs the statement again.
        RequeueJob = $"""
            WITH target AS (
                SELECT {JobColumns("j")}, j.state AS from_state
                FROM {s}.jobs AS j
                WHERE j.id = @id AND j.namespace = @namespace
                FOR UPDATE
            ), holder AS (
                SELECT h.id
                FROM {s}.jobs AS h, target
                WHERE target.unique_key IS NOT NULL AND h.unique_key = target.unique_key AND h.namespace = @namespace
                    AND h.state IN ({active}) AND h.id <> target.id
                LIMIT 1
            ), changed AS (
                UPDATE {s}.jobs AS j
                SET state = {enqueued}, attempt = 0, cancel_requested = false, retry_at = NULL, result = NULL, result_size = NULL,
                    enqueued_at = now(), enqueue_order = {nextEnqueueOrder}
                FROM target
                WHERE j.id = target.id
                    AND (target.from_state = @required_state OR (@required_state IS NULL AND target.from_state IN ({finished})))
                    AND NOT EXISTS (SELECT 1 FROM holder)
                RETURNING {JobColumns("j")}, target.from_state
            ), recorded AS (
                INSERT INTO {s}.job_transitions (job_id, from_state, to_state, at, node, reason)
                SELECT id, from_state, {enqueued}, now(), @node, {Number(JobTransitionReason.Requeued)} FROM changed
            )
            SELECT true AS requeued, changed.*, NULL::bigint AS holder_id, {Notify} FROM changed
            UNION ALL
            SELECT false, {JobColumns("target")}, target.from_state, (SELECT id FROM holder), NULL::text
            FROM target
            WHERE NOT EXISTS (SELECT 1 FROM changed)
            """;

        // QueryDeadLetteredJobs for one tag, walked from the tag's index entries in id order, so a rare tag costs a few
        // pages and a common one stops at the page's end, however many jobs are stored: matching the entries to jobs
        // by the text of their ids could not use the jobs' key. A common tag few of whose jobs are dead-lettered costs a
        // key probe per entry walked, still bounded by the tag's entries rather than the table. Neither join condition
        // is mirrored the other way round: given both, the planner walks the jobs' key for a common tag instead. The
        // entries are bounded and ordered by the whole key, which within one tag is the ids' order. Equalities on the
        // index name and value would position the scan by them alone, so a page after the cursor would read every entry
        // before it; a bare comparison of job_id lets job_index_job serve the cursor, reading every entry past it of every
        // value. Every job id sorts after '' in the "C" collation. The namespace is judged on the job alone: an entry's
        // job is in the namespace that wrote the entry, and a filter on the entry would read each entry's row.
        QueryDeadLetteredJobsByTag = $"""
            SELECT j.id
            FROM {s}.job_index AS x
            JOIN {s}.jobs AS j ON j.id = {StoreIdOf("x.job_id")}
            CROSS JOIN LATERAL (
                SELECT t.at FROM {s}.job_transitions AS t WHERE t.job_id = j.id ORDER BY t.id DESC LIMIT 1
            ) AS latest
            WHERE (x.index_name, x.value, x.job_id) > ('{IJobIndex.TagIndex}', @tag, coalesce(@after, ''))
                AND (x.index_name, x.value) <= ('{IJobIndex.TagIndex}', @tag)
                AND j.state = {deadLettered} AND j.namespace = @namespace
                AND (@names IS NULL OR j.name = ANY(@names))
                AND (@queue IS NULL OR j.queue = @queue)
                AND (@from IS NULL OR latest.at >= @from)
                AND (@before IS NULL OR latest.at < @before)
            ORDER BY x.index_name, x.value, x.job_id
            LIMIT @size
            """;

        // Locked first, so a claim either committed before and the job is refused as processing, or skips the locked row
        // and finds it gone. History goes with the job by its foreign key; index entries are removed by the job's id.
        DeleteJob = $"""
            WITH target AS (
                SELECT {JobColumns("j")}
                FROM {s}.jobs AS j
                WHERE j.id = @id AND j.namespace = @namespace
                FOR UPDATE
            ), removed AS (
                DELETE FROM {s}.jobs AS j
                USING target
                WHERE j.id = target.id AND target.state <> {processing}
                RETURNING j.id
            ), unindexed AS (
                DELETE FROM {s}.job_index AS x
                WHERE x.job_id = @job_id AND x.namespace = @namespace AND EXISTS (SELECT 1 FROM removed)
            )
            SELECT * FROM target
            """;

        NotifyWork = "SELECT pg_notify(@channel, '')";

        GetQueue = $"SELECT is_paused, concurrency_limit FROM {s}.queues WHERE name = @name";

        UpsertQueue = $"""
            INSERT INTO {s}.queues (name, is_paused, concurrency_limit) VALUES (@name, @is_paused, @concurrency_limit)
            ON CONFLICT (name) DO UPDATE SET is_paused = excluded.is_paused, concurrency_limit = excluded.concurrency_limit
            """;

        DeleteQueue = $"DELETE FROM {s}.queues WHERE name = @name";

        SetMaintenance = $"UPDATE {s}.store_state SET maintenance_on = @maintenance_on WHERE maintenance_on <> @maintenance_on";

        GetProcessingControls = $"""
            SELECT maintenance_on FROM {s}.store_state;
            SELECT name, is_paused, concurrency_limit FROM {s}.queues ORDER BY name
            """;

        RecordHeartbeat = $"""
            INSERT INTO {s}.nodes (node, names, recurring_jobs, last_heartbeat_at, namespace)
            VALUES (@node, @names, jsonb_object(@recurring_keys, @recurring_values), now(), @namespace)
            ON CONFLICT (node) DO UPDATE
            SET names = excluded.names, recurring_jobs = excluded.recurring_jobs, last_heartbeat_at = excluded.last_heartbeat_at,
                namespace = excluded.namespace, stopped_at = NULL
            """;

        RecordNodeStopped = $"UPDATE {s}.nodes SET stopped_at = now() WHERE node = @node";

        ReturnUnroutableJobs = $"""
            WITH parked AS (
                SELECT id
                FROM {s}.jobs
                WHERE state = {unroutable} AND name = ANY(@names) AND namespace = @namespace
                ORDER BY id
                LIMIT @max_count
                FOR UPDATE SKIP LOCKED
            ), moved AS (
                UPDATE {s}.jobs AS j
                SET state = {enqueued}, enqueued_at = now(), enqueue_order = {nextEnqueueOrder}
                FROM parked
                WHERE j.id = parked.id
                RETURNING j.id
            ), recorded AS (
                INSERT INTO {s}.job_transitions (job_id, from_state, to_state, at, node, reason)
                SELECT id, {unroutable}, {enqueued}, now(), @node, {Number(JobTransitionReason.HandlerRegistered)} FROM moved
            )
            SELECT id, {Notify} FROM moved ORDER BY id
            """;

        // SHARE mode waits for heartbeats being written and holds new ones back until the transaction ends, while the
        // sweeps of other nodes still run side by side. The marking statement after it then reads every heartbeat
        // committed before it, so no job is marked while a live node lists its name.
        LockNodesAgainstHeartbeats = $"LOCK TABLE {s}.nodes IN SHARE MODE";

        // Only the namespace's live nodes route its jobs; a node that records no namespace is of a release before
        // namespaces and counts as the default's.
        MarkUnroutableJobs = $"""
            WITH routable AS (
                SELECT DISTINCT unnest(names) AS name
                FROM {s}.nodes
                WHERE last_heartbeat_at > now() - @node_lost_after AND coalesce(namespace, '{StoreNamespace.Default}') = @namespace
            ), stale AS (
                SELECT w.id, w.enqueued_at
                FROM {s}.jobs AS w
                WHERE w.state = {enqueued} AND w.enqueued_at < now() - @unroutable_after AND w.namespace = @namespace
                    AND NOT EXISTS (SELECT 1 FROM routable WHERE routable.name = w.name)
                ORDER BY w.enqueued_at, w.id
                LIMIT @max_count
                FOR UPDATE SKIP LOCKED
            ), moved AS (
                UPDATE {s}.jobs AS j
                SET state = {unroutable}
                FROM stale
                WHERE j.id = stale.id
                RETURNING {JobColumns("j")}, stale.enqueued_at AS waited_since
            ), recorded AS (
                INSERT INTO {s}.job_transitions (job_id, from_state, to_state, at, node, reason)
                SELECT id, {enqueued}, {unroutable}, now(), @node, {Number(JobTransitionReason.Unroutable)} FROM moved
            )
            SELECT * FROM moved ORDER BY waited_since, id
            """;

        // The namespace's nodes, and every node of a release before namespaces, which records none: a node refuses to
        // start in a namespace other than the default beside a live one of those. A starting node may read the nodes
        // before it migrates, so the read works on a schema from before either column too, where no node records one.
        GetNodes = $"""
            SELECT node, names, recurring_jobs::text, last_heartbeat_at, recorded.namespace, recorded.stopped_at
            FROM {s}.nodes AS n
            CROSS JOIN LATERAL (
                SELECT to_jsonb(n) ->> 'namespace' AS namespace, (to_jsonb(n) ->> 'stopped_at')::timestamptz AS stopped_at) AS recorded
            WHERE recorded.namespace = @namespace OR recorded.namespace IS NULL
            ORDER BY node
            """;

        // The dashboard's page of nodes: the namespace's and those of a release before namespaces, each read through
        // nodes_by_namespace from the cursor in node order, merged. It runs on a schema of this release only.
        const string NodeColumns = "node, names, recurring_jobs::text, last_heartbeat_at, namespace, stopped_at";
        GetNodePage = $"""
            SELECT n.* FROM (
                (SELECT {NodeColumns} FROM {s}.nodes
                    WHERE namespace = @namespace AND node > coalesce(@after, '') ORDER BY node LIMIT @max_count)
                UNION ALL
                (SELECT {NodeColumns} FROM {s}.nodes
                    WHERE namespace IS NULL AND node > coalesce(@after, '') ORDER BY node LIMIT @max_count)
            ) AS n
            ORDER BY n.node
            LIMIT @max_count
            """;

        // The overview's latest heartbeat: one backward seek of nodes_by_heartbeat for the namespace and, in the default
        // namespace, one for the nodes of a release before namespaces (@unnamed). greatest ignores a null. The order names
        // the namespace too, as IS NULL does not make it a constant of the order: max(), or an order by the heartbeat
        // alone, walked nodes_heartbeat back past every node of a namespace with a newer heartbeat.
        GetLatestHeartbeat = $"""
            SELECT greatest(
                (SELECT n.last_heartbeat_at FROM {s}.nodes AS n WHERE n.namespace = @namespace
                    ORDER BY n.namespace DESC, n.last_heartbeat_at DESC LIMIT 1),
                (SELECT n.last_heartbeat_at FROM {s}.nodes AS n WHERE @unnamed AND n.namespace IS NULL
                    ORDER BY n.namespace DESC, n.last_heartbeat_at DESC LIMIT 1))
            """;

        // The dashboard's page of the nodes seen since a time. The samples' nodes are walked by a skip scan of the samples'
        // primary key: each step is one seek to the next node past the one before, and a node is kept when one probe of the
        // key finds a sample at or after @sample_since, so the walk reads no sample and stops once the page is full. The
        // nodes with a recent heartbeat are read as a range of nodes_by_heartbeat, the namespace's and, in the default
        // namespace, those of a release before namespaces (@unnamed), then those past the cursor are sorted: the reads are
        // bounded by the nodes seen since @heartbeat_since. OFFSET 0 keeps the cursor and the order out of the range read;
        // given them, the planner walked nodes_by_namespace from the cursor through every stopped node's record. Each page
        // node's record is one probe of the key: LIMIT 1 keeps the lookup from being planned as a join, which for a small
        // page hashed every record of the namespace, read whole. Names compare in the "C" collation, by UTF-8 byte, so by
        // code point.
        GetSeenNodePage = $"""
            WITH RECURSIVE walk (node) AS (
                SELECT (SELECT t.node FROM {s}.node_samples AS t
                    WHERE t.namespace = @namespace AND t.node > coalesce(@after, '') ORDER BY t.node LIMIT 1)
                UNION ALL
                SELECT (SELECT t.node FROM {s}.node_samples AS t
                    WHERE t.namespace = @namespace AND t.node > walk.node ORDER BY t.node LIMIT 1)
                FROM walk
                WHERE walk.node IS NOT NULL
            ), sampled AS (
                SELECT walk.node FROM walk
                WHERE @sample_since::timestamptz IS NOT NULL AND walk.node IS NOT NULL
                    AND EXISTS (SELECT 1 FROM {s}.node_samples AS t
                        WHERE t.namespace = @namespace AND t.node = walk.node AND t.taken_at >= @sample_since)
                LIMIT @max_count
            ), beating AS (
                SELECT b.node FROM (
                    SELECT n.node FROM {s}.nodes AS n WHERE n.namespace = @namespace AND n.last_heartbeat_at >= @heartbeat_since
                    UNION ALL
                    SELECT n.node FROM {s}.nodes AS n WHERE @unnamed AND n.namespace IS NULL AND n.last_heartbeat_at >= @heartbeat_since
                    OFFSET 0
                ) AS b
                WHERE b.node > coalesce(@after, '')
                ORDER BY b.node
                LIMIT @max_count
            ), page AS (
                SELECT sampled.node FROM sampled
                UNION
                SELECT beating.node FROM beating
                ORDER BY 1
                LIMIT @max_count
            )
            SELECT page.node, r.names, r.recurring_jobs::text, r.last_heartbeat_at, r.namespace, r.stopped_at
            FROM page
            LEFT JOIN LATERAL (
                SELECT r.names, r.recurring_jobs, r.last_heartbeat_at, r.namespace, r.stopped_at FROM {s}.nodes AS r
                WHERE r.node = page.node AND (r.namespace = @namespace OR (@unnamed AND r.namespace IS NULL))
                LIMIT 1
            ) AS r ON true
            ORDER BY page.node
            """;

        GetSchedulingLag = $"""
            SELECT now(), min(j.enqueued_at)
            FROM {s}.jobs AS j
            WHERE j.state = {enqueued} AND j.namespace = @namespace
                AND NOT (SELECT maintenance_on FROM {s}.store_state)
                AND NOT EXISTS (SELECT 1 FROM {s}.queues AS c WHERE c.name = j.queue AND c.is_paused)
            """;

        GetQueueDepths = $"SELECT j.queue, count(*) FROM {s}.jobs AS j WHERE j.state = {enqueued} AND j.namespace = @namespace GROUP BY j.queue";

        // The first queue past the one given that holds an enqueued job of any namespace: one entry of jobs_enqueued, the
        // first of the next queue, so the walk never reads a queue's backlog.
        string NextEnqueuedQueue(string previous) => $"""
            SELECT e.queue FROM {s}.jobs AS e
            WHERE e.state = {enqueued} AND e.queue > {previous}
            ORDER BY e.queue
            LIMIT 1
            """;

        // Whether the namespace has an enqueued job in the queue: one probe of jobs_enqueued_namespace.
        string HasEnqueued(string queue) =>
            $"EXISTS (SELECT 1 FROM {s}.jobs AS m WHERE m.state = {enqueued} AND m.queue = {queue} AND m.namespace = @namespace)";

        // The dashboard's page of queues. The walk steps from queue to queue that holds an enqueued job of any namespace,
        // one seek each, and keeps the namespace's (one probe each) until it has @max_count of them, so it reads the
        // queues up to the page's last and none of their backlogs. The queues with a setting come from the queues table's
        // key. The page's depths are counted through jobs_enqueued_namespace, each over that queue's enqueued jobs of the
        // namespace alone. Each OFFSET 0 keeps a step's seek and probe from being inlined where their columns are used, which
        // would run each of them again. Names compare in the "C" collation, by UTF-8 byte, so by code point.
        GetQueuePage = $"""
            WITH RECURSIVE walk (queue, mine, taken) AS (
                SELECT first.queue, first.mine, CASE WHEN first.mine THEN 1 ELSE 0 END
                FROM (
                    SELECT found.queue, {HasEnqueued("found.queue")} AS mine
                    FROM (SELECT ({NextEnqueuedQueue("coalesce(@after, '')")}) AS queue OFFSET 0) AS found
                    OFFSET 0
                ) AS first
                UNION ALL
                SELECT next.queue, next.mine, walk.taken + CASE WHEN next.mine THEN 1 ELSE 0 END
                FROM walk
                CROSS JOIN LATERAL (
                    SELECT found.queue, {HasEnqueued("found.queue")} AS mine
                    FROM (SELECT ({NextEnqueuedQueue("walk.queue")}) AS queue OFFSET 0) AS found
                    OFFSET 0
                ) AS next
                WHERE walk.queue IS NOT NULL AND walk.taken < @max_count
            ), page AS (
                SELECT walk.queue FROM walk WHERE walk.mine
                UNION
                (SELECT c.name FROM {s}.queues AS c WHERE c.name > coalesce(@after, '') ORDER BY c.name LIMIT @max_count)
                ORDER BY 1
                LIMIT @max_count
            )
            SELECT page.queue,
                (SELECT count(*) FROM {s}.jobs AS d WHERE d.state = {enqueued} AND d.queue = page.queue AND d.namespace = @namespace),
                coalesce(c.is_paused, false), c.concurrency_limit
            FROM page
            LEFT JOIN {s}.queues AS c ON c.name = page.queue
            ORDER BY page.queue
            """;

        // One statement, so one snapshot: a row per state, each carrying the window's counts and now(). The counts read
        // indexes, never a table: the window's successes and failed attempts are range seeks of job_transitions_finished
        // and job_transitions_failed_at, each transition with a probe of its job's namespace, as transitions carry none,
        // written as a scalar subquery so that a window of many transitions is not joined to every job of the table;
        // each state's count reads that state's entries of jobs_by_state alone. A count per state, rather than one
        // grouping, keeps the planner from reading the table instead, as it does for a grouping of most of it. The count
        // still reads one index entry per stored job. The window is capped at the earliest .NET time, which keeps now()
        // minus it inside PostgreSQL's range.
        var failedAttemptReasons = string.Join(", ", JobCounts.FailedAttemptReasons.Order().Select(static reason => Number(reason)));
        var states = string.Join(", ", Enum.GetValues<JobState>().Select(static state => Number(state)));
        GetJobCounts = $"""
            WITH since AS (
                SELECT now() - least(@window, now() - {MinTime}) AS at
            ), recent AS (
                SELECT
                    (SELECT count(*) FROM {s}.job_transitions AS t
                        WHERE t.to_state = {succeeded} AND t.at > since.at AND t.at <= now()
                            AND (SELECT j.namespace FROM {s}.jobs AS j WHERE j.id = t.job_id) = @namespace) AS succeeded,
                    (SELECT count(*) FROM {s}.job_transitions AS t
                        WHERE t.reason IN ({failedAttemptReasons}) AND t.at > since.at AND t.at <= now()
                            AND (SELECT j.namespace FROM {s}.jobs AS j WHERE j.id = t.job_id) = @namespace) AS failed_attempts
                FROM since
            )
            SELECT now(), recent.succeeded, recent.failed_attempts, listed.state,
                (SELECT count(*) FROM {s}.jobs AS j WHERE j.namespace = @namespace AND j.state = listed.state)
            FROM recent
            CROSS JOIN unnest(ARRAY[{states}]) AS listed(state)
            """;

        // QueryJobs filtered by a tag or a correlation id, walked from that value's index entries in descending id
        // order, so a rare value costs a few pages and a common one stops at the page's end, however many jobs are
        // stored: matching the entries to jobs by the text of their ids could not use the jobs' key. @index_name and
        // @value are the walked entries; @also_index and @also_value, when given, a second value the job must be filed
        // under, one key probe per entry walked. A common value with a filter few of its jobs pass costs a probe per
        // entry, bounded by the value's entries rather than the table. The entries are bounded and ordered by the whole
        // key, as in QueryDeadLetteredJobsByTag and for the same reason; every job id sorts before '~' in the "C"
        // collation, as a JobId holds only '-', '_', digits and lowercase letters. The namespace is judged on the job, as
        // in QueryDeadLetteredJobsByTag.
        QueryJobsByIndex = $"""
            SELECT {SummaryColumns("j")}
            FROM {s}.job_index AS x
            JOIN {s}.jobs AS j ON j.id = {StoreIdOf("x.job_id")}
            WHERE (x.index_name, x.value, x.job_id) < (@index_name, @value, coalesce(@after, '~'))
                AND (x.index_name, x.value) >= (@index_name, @value)
                AND (@also_value IS NULL OR EXISTS (
                    SELECT 1 FROM {s}.job_index AS y
                    WHERE y.index_name = @also_index AND y.value = @also_value AND y.job_id = x.job_id))
                AND j.namespace = @namespace
                AND (@state IS NULL OR j.state = @state)
                AND (@names IS NULL OR j.name = ANY(@names))
                AND (@queue IS NULL OR j.queue = @queue)
                AND (@parent_id IS NULL OR j.parent_id = @parent_id)
                AND (@from IS NULL OR j.created_at >= @from)
                AND (@before IS NULL OR j.created_at < @before)
            ORDER BY x.index_name DESC, x.value DESC, x.job_id DESC
            LIMIT @size
            """;

        const string RecurringColumns =
            "name, origin, state, state_before_orphan, job_name, schedule, time_mode, time_zone, misfire_policy, " +
            "overlap_policy, orphan_policy, allow_runtime_override, payload, definition_hash, next_run_at, " +
            "max_queued_occurrences, max_run_all_occurrences, active_from, active_until, version";
        const string RecurringValues =
            "@name, @origin, @state, @state_before_orphan, @job_name, @schedule, @time_mode, @time_zone, @misfire_policy, " +
            "@overlap_policy, @orphan_policy, @allow_runtime_override, @payload, @definition_hash, @next_run_at, " +
            "@max_queued_occurrences, @max_run_all_occurrences, @active_from, @active_until";

        // A starting node reads the recurring jobs before it migrates, so the read works on a schema from before the
        // occurrence maximums, validity windows and namespaces too, reading 1, no bound, or the default namespace for a
        // column not added yet.
        GetRecurringJobs = $"""
            SELECT name, origin, state, state_before_orphan, job_name, schedule, time_mode, time_zone, misfire_policy,
                overlap_policy, orphan_policy, allow_runtime_override, payload, definition_hash, next_run_at,
                coalesce((to_jsonb(r) ->> 'max_queued_occurrences')::integer, 1),
                coalesce((to_jsonb(r) ->> 'max_run_all_occurrences')::integer, 1),
                (to_jsonb(r) ->> 'active_from')::timestamptz, (to_jsonb(r) ->> 'active_until')::timestamptz, version
            FROM {s}.recurring_jobs AS r
            WHERE coalesce(to_jsonb(r) ->> 'namespace', '{StoreNamespace.Default}') = @namespace
            ORDER BY name
            """;

        // Names are unique across the store, so a name another namespace holds is not added either; the caller tells
        // the two apart with RecurringJobNamespace.
        AddRecurringJob = $"""
            INSERT INTO {s}.recurring_jobs ({RecurringColumns}, namespace)
            VALUES ({RecurringValues}, nextval('{s}.recurring_versions'), @namespace)
            ON CONFLICT (name) DO NOTHING
            """;

        RecurringJobNamespace = $"SELECT namespace FROM {s}.recurring_jobs WHERE name = @name";

        // A trigger lands only while maintenance is off and the NextRunAt it read has come by the database's clock. Time
        // is the statement's, not the transaction's: the write runs after the locks it waited for.
        ReplaceRecurringJob = $"""
            UPDATE {s}.recurring_jobs
            SET ({RecurringColumns}) = ({RecurringValues}, nextval('{s}.recurring_versions'))
            WHERE name = @name AND namespace = @namespace AND version = @read_version
                AND (@lands_before IS NULL OR statement_timestamp() < @lands_before)
                AND (NOT @is_trigger OR (NOT (SELECT maintenance_on FROM {s}.store_state) AND @read_next_run_at <= statement_timestamp()))
            RETURNING version
            """;

        GetDueRecurringJobs = $"""
            SELECT {RecurringColumns} FROM {s}.recurring_jobs
            WHERE state = {Number(RecurringJobState.Active)} AND next_run_at <= now() AND namespace = @namespace
            ORDER BY next_run_at, name
            LIMIT @max_count
            """;

        // The dashboard's page of recurring jobs, read through recurring_jobs_by_namespace from the cursor. It runs on a
        // schema of this release only, unlike GetRecurringJobs.
        // One probe of the primary key.
        GetRecurringJob = $"""
            SELECT {RecurringColumns} FROM {s}.recurring_jobs
            WHERE name = @name AND namespace = @namespace
            """;

        GetRecurringJobPage = $"""
            SELECT {RecurringColumns} FROM {s}.recurring_jobs
            WHERE namespace = @namespace AND name > coalesce(@after, '')
            ORDER BY name
            LIMIT @max_count
            """;

        TakeOccurrencesLock = "SELECT pg_advisory_xact_lock(@occurrences_key)";

        // The occurrences of a name that a new one can find in the way or supersede: the waiting ones, and the started
        // ones whose job is stored and active (Unroutable included). Every other occurrence holds nothing back. The
        // active jobs are locked, in id order and before the transaction writes anything, so no other node moves one
        // between this read and the decision; a job that finished while its lock was waited for drops out.
        GetOpenOccurrences = $"""
            WITH started AS (
                SELECT o.id, o.state, j.id AS job_id, j.state AS job_state
                FROM {s}.recurring_occurrences AS o
                JOIN {s}.jobs AS j ON j.occurrence_id = o.id AND j.state IN ({active}) AND j.namespace = @namespace
                WHERE o.name = @name AND o.namespace = @namespace
                ORDER BY j.id
                FOR UPDATE OF j
            )
            SELECT id, state, job_id, job_state FROM started
            UNION ALL
            SELECT o.id, o.state, NULL, NULL
            FROM {s}.recurring_occurrences AS o
            WHERE o.name = @name AND o.namespace = @namespace AND o.state = {Number(RecurringOccurrenceState.Waiting)}
            ORDER BY 1
            """;

        // A waiting occurrence keeps its job; a skipped one records the name's outcome in the same statement.
        InsertOccurrence = $"""
            WITH occurrence AS (
                INSERT INTO {s}.recurring_occurrences (name, state, skip_reason, scheduled_for, job_name, payload, queue,
                    priority, max_attempts, retry_delay_ticks, timeout_ticks, parent_id, trace_parent, trace_state,
                    concurrency_key, rate_limit_key, long_running, tags, correlation_id, parameters, namespace)
                VALUES (@name, @state, @skip_reason, coalesce(@scheduled_for, now()), @job_name, @payload, @queue,
                    @priority, @max_attempts, @retry_delay_ticks, @timeout_ticks, @parent_id, @trace_parent, @trace_state,
                    @concurrency_key, @rate_limit_key, @long_running, @tags, @correlation_id,
                    jsonb_object(@parameter_keys, @parameter_values), @namespace)
                RETURNING id, name, state, skip_reason, scheduled_for
            ), outcome AS (
                INSERT INTO {s}.recurring_outcomes AS r (name, kind, occurrence_id, scheduled_for, job_id, skip_reason, at, namespace)
                SELECT name, {Number(RecurringJobOutcomeKind.Skipped)}, id, scheduled_for, NULL, skip_reason, now(), @namespace
                FROM occurrence WHERE state = {Number(RecurringOccurrenceState.Skipped)}
                {OutcomeConflict}
            )
            SELECT id, scheduled_for FROM occurrence
            """;

        GetWaitingOccurrenceJob = $"""
            SELECT scheduled_for, job_name, payload, queue, priority, max_attempts, retry_delay_ticks, timeout_ticks,
                parent_id, trace_parent, trace_state, concurrency_key, rate_limit_key, coalesce(long_running, false),
                coalesce(tags, ARRAY[]::text[]), correlation_id, coalesce(parameters, jsonb_build_object())::text
            FROM {s}.recurring_occurrences
            WHERE id = @occurrence_id AND namespace = @namespace AND state = {Number(RecurringOccurrenceState.Waiting)}
            """;

        // Enqueues the occurrence's job, as CreateJob enqueues one without a time, and records the occurrence started
        // with it. The occurrence's row was written by an earlier statement of the caller's transaction.
        StartOccurrence = $"""
            WITH job AS (
                INSERT INTO {s}.jobs AS j (name, queue, priority, state, payload, created_at, enqueued_at, enqueue_order,
                    max_attempts, retry_delay_ticks, timeout_ticks, parent_id, trace_parent, trace_state, occurrence_id,
                    concurrency_key, rate_limit_key, long_running, tags, correlation_id, parameters, namespace)
                VALUES (@name, @queue, @priority, {enqueued}, @payload, now(), now(), {nextEnqueueOrder},
                    @max_attempts, @retry_delay_ticks, @timeout_ticks, @parent_id, @trace_parent, @trace_state, @occurrence_id,
                    @concurrency_key, @rate_limit_key, @long_running, @tags, @correlation_id,
                    jsonb_object(@parameter_keys, @parameter_values), @namespace)
                RETURNING {JobColumns("j")}
            ), linked AS (
                UPDATE {s}.recurring_occurrences AS o
                SET state = {Number(RecurringOccurrenceState.Started)}, job_id = job.id, job_name = NULL, payload = NULL,
                    queue = NULL, priority = NULL, max_attempts = NULL, retry_delay_ticks = NULL, timeout_ticks = NULL,
                    parent_id = NULL, trace_parent = NULL, trace_state = NULL, concurrency_key = NULL, rate_limit_key = NULL,
                    long_running = NULL, tags = NULL, correlation_id = NULL, parameters = NULL
                FROM job
                WHERE o.id = @occurrence_id AND o.namespace = @namespace
            ), recorded AS (
                INSERT INTO {s}.job_transitions (job_id, from_state, to_state, at, node, reason)
                SELECT id, NULL, {enqueued}, now(), @node, {Number(JobTransitionReason.Created)} FROM job
            ), {IndexCreated("job")}
            SELECT job.*, {Notify} FROM job
            """;

        // Skips the name's waiting occurrences, oldest first, and records the last one skipped as the name's outcome.
        SkipWaitingOccurrences = $"""
            WITH skipped AS (
                UPDATE {s}.recurring_occurrences AS o
                SET state = {Number(RecurringOccurrenceState.Skipped)}, skip_reason = @skip_reason, job_name = NULL,
                    payload = NULL, queue = NULL, priority = NULL, max_attempts = NULL, retry_delay_ticks = NULL,
                    timeout_ticks = NULL, parent_id = NULL, trace_parent = NULL, trace_state = NULL, concurrency_key = NULL,
                    rate_limit_key = NULL, long_running = NULL, tags = NULL, correlation_id = NULL, parameters = NULL
                WHERE o.id IN (
                    SELECT id FROM {s}.recurring_occurrences
                    WHERE name = @name AND namespace = @namespace AND state = {Number(RecurringOccurrenceState.Waiting)}
                    ORDER BY id
                    LIMIT @max_count)
                RETURNING o.id, o.name, o.skip_reason, o.scheduled_for
            ), outcome AS (
                INSERT INTO {s}.recurring_outcomes AS r (name, kind, occurrence_id, scheduled_for, job_id, skip_reason, at, namespace)
                SELECT DISTINCT ON (name) name, {Number(RecurringJobOutcomeKind.Skipped)}, id, scheduled_for, NULL::bigint, skip_reason, now(),
                    @namespace
                FROM skipped
                ORDER BY name, id DESC
                {OutcomeConflict}
            )
            SELECT id, scheduled_for FROM skipped ORDER BY id
            """;

        GetNamesWithWaitingOccurrences = $"""
            SELECT DISTINCT name FROM {s}.recurring_occurrences
            WHERE state = {Number(RecurringOccurrenceState.Waiting)} AND namespace = @namespace
            ORDER BY name
            """;

        RecurringJobExists = $"SELECT EXISTS (SELECT 1 FROM {s}.recurring_jobs WHERE name = @name AND namespace = @namespace)";

        GetOccurrences = $"""
            SELECT id, state, scheduled_for, job_id, skip_reason
            FROM {s}.recurring_occurrences
            WHERE name = @name AND namespace = @namespace
            ORDER BY id
            """;

        // The newest occurrences first, by the (name, id) index, then each one's job and its latest attempt by
        // job_transitions (job_id, id): the latest transition into Processing and the first out of it after that.
        GetLatestOccurrences = $"""
            SELECT o.id, o.state, o.scheduled_for, o.job_id, o.skip_reason, j.state, attempt.started_at, attempt.ended_at
            FROM (
                SELECT id, state, scheduled_for, job_id, skip_reason
                FROM {s}.recurring_occurrences
                WHERE name = @name AND namespace = @namespace
                ORDER BY id DESC
                LIMIT @max_count
            ) AS o
            LEFT JOIN {s}.jobs AS j ON j.id = o.job_id AND j.namespace = @namespace
            LEFT JOIN LATERAL (
                SELECT started.at AS started_at, (
                    SELECT ended.at FROM {s}.job_transitions AS ended
                    WHERE ended.job_id = j.id AND ended.id > started.id AND ended.from_state = {processing}
                    ORDER BY ended.id
                    LIMIT 1) AS ended_at
                FROM {s}.job_transitions AS started
                WHERE started.job_id = j.id AND started.to_state = {processing}
                ORDER BY started.id DESC
                LIMIT 1
            ) AS attempt ON true
            ORDER BY o.id DESC
            """;

        GetLastOutcome = $"""
            SELECT kind, occurrence_id, scheduled_for, job_id, skip_reason, at
            FROM {s}.recurring_outcomes
            WHERE name = @name AND namespace = @namespace
            """;

        // One probe of the primary key per name.
        GetLastOutcomes = $"""
            SELECT kind, occurrence_id, scheduled_for, job_id, skip_reason, at, name
            FROM {s}.recurring_outcomes
            WHERE name = ANY(@names) AND namespace = @namespace
            """;

        InsertMiss = $"""
            INSERT INTO {s}.recurring_misses (name, first_missed, last_missed, missed_count, dropped_count, dropped_by,
                recorded_at, occurrence_ids, occurrence_states, occurrence_skip_reasons, occurrence_scheduled_for, occurrence_job_ids,
                namespace)
            VALUES (@name, @first_missed, @last_missed, @missed_count, @dropped_count, @dropped_by, now(),
                @occurrence_ids, @occurrence_states, @occurrence_skip_reasons, @occurrence_scheduled_for, @occurrence_job_ids,
                @namespace)
            RETURNING id, recorded_at
            """;

        GetMisses = $"""
            SELECT id, name, first_missed, last_missed, missed_count, dropped_count, dropped_by, recorded_at,
                occurrence_ids, occurrence_states, occurrence_skip_reasons, occurrence_scheduled_for, occurrence_job_ids
            FROM {s}.recurring_misses
            WHERE id > @after AND namespace = @namespace
            ORDER BY id
            LIMIT @max_count
            """;

        // Each record is locked before it is removed, so callers on several nodes at once remove each one once. The ids go
        // to the delete as an array, so it probes the primary key once per record: with IN (subquery), a batch of records
        // was planned as a hash join over the whole table.
        RemoveExpiredMisses = $"""
            DELETE FROM {s}.recurring_misses
            WHERE id = ANY(ARRAY(
                SELECT id FROM {s}.recurring_misses
                WHERE recorded_at < now() - @retention AND namespace = @namespace
                ORDER BY recorded_at, id
                LIMIT @max_count
                FOR UPDATE SKIP LOCKED))
            """;

        RemoveRecurringJob = $"""
            DELETE FROM {s}.recurring_jobs
            WHERE name = @name AND namespace = @namespace AND version = @read_version
                AND (@lands_before IS NULL OR statement_timestamp() < @lands_before)
            """;

        // The primary key has no namespace: an entry another namespace holds for the same job id is not added again.
        AddIndexEntry = $"""
            INSERT INTO {s}.job_index (index_name, value, job_id, namespace) VALUES (@index_name, @value, @job_id, @namespace)
            ON CONFLICT DO NOTHING
            """;

        // One statement, so the check of the job's state, lease and tags and the write are one atomic step. The row is
        // locked first: a write that commits while this one waits is seen, as the lock reads the row's latest version,
        // and two adds to one job take turns, so neither passes the limit. No row back when the attempt does not hold the
        // job; otherwise whether it already carried the tag and whether this call added it, neither meaning it was full.
        AddJobTag = $"""
            WITH target AS (
                SELECT j.id, j.tags
                FROM {s}.jobs AS j
                WHERE j.id = @id AND j.namespace = @namespace AND j.state = {processing} AND j.lease_token = @lease_token
                FOR UPDATE
            ), added AS (
                UPDATE {s}.jobs AS j
                SET tags = array_append(j.tags, @tag)
                FROM target
                WHERE j.id = target.id AND NOT (@tag = ANY(target.tags)) AND cardinality(target.tags) < {NewJob.MaxTagCount}
                RETURNING j.id
            ), indexed AS (
                INSERT INTO {s}.job_index (index_name, value, job_id, namespace)
                SELECT '{IJobIndex.TagIndex}', @tag, lpad(added.id::text, 19, '0'), @namespace FROM added
                ON CONFLICT DO NOTHING
            )
            SELECT @tag = ANY(target.tags), EXISTS (SELECT 1 FROM added)
            FROM target
            """;

        RemoveIndexEntry = $"""
            DELETE FROM {s}.job_index
            WHERE index_name = @index_name AND value = @value AND job_id = @job_id AND namespace = @namespace
            """;

        QueryIndex = $"""
            SELECT job_id
            FROM {s}.job_index
            WHERE index_name = @index_name AND value = @value AND (@after IS NULL OR job_id > @after) AND namespace = @namespace
            ORDER BY job_id
            LIMIT @size
            """;

        CountIndex = $"SELECT count(*) FROM {s}.job_index WHERE index_name = @index_name AND value = @value AND namespace = @namespace";

        // FOR NO KEY UPDATE, as no key changes: FOR UPDATE would also block other sessions' inserts that reference the job,
        // its transitions and log lines, until the append commits.
        LockHeldJob = $"""
            SELECT j.id
            FROM {s}.jobs AS j
            WHERE j.id = @id AND j.namespace = @namespace AND j.state = {processing} AND j.lease_token = @lease_token
            FOR NO KEY UPDATE
            """;

        // Runs after LockHeldJob, in its transaction but as a statement of its own: under read committed it then sees the
        // lines and size an append that held the lock before committed, while one statement that waited for the lock
        // would number its lines from a snapshot taken before them. Sizes are positive, so the lines whose running size
        // fits are a prefix of the given ones. A line's properties are its slice of the flattened keys and values; a
        // slice's colon is spaced, as Npgsql reads ':name' as a parameter. No row back when the run does not hold the job.
        AppendJobLog = $"""
            WITH target AS (
                SELECT j.id, j.log_size, j.log_truncated
                FROM {s}.jobs AS j
                WHERE j.id = @id AND j.namespace = @namespace AND j.state = {processing} AND j.lease_token = @lease_token
            ), given AS (
                SELECT l.n, l.attempt, l.logged_at, l.level, l.category, l.message, l.exception, l.size, l.property_count,
                    sum(l.size) OVER (ORDER BY l.n) AS size_through,
                    (sum(l.property_count) OVER (ORDER BY l.n))::integer AS properties_through
                FROM unnest(@attempts, @logged_at, @levels, @categories, @messages, @exceptions, @sizes, @property_counts)
                    WITH ORDINALITY AS l(attempt, logged_at, level, category, message, exception, size, property_count, n)
            ), kept AS (
                SELECT g.*
                FROM given AS g, target AS t
                WHERE NOT t.log_truncated AND t.log_size + g.size_through <= @limit
            ), last_line AS (
                SELECT coalesce(max(l.line_no), 0) AS line_no
                FROM {s}.job_log_lines AS l
                WHERE l.job_id = (SELECT id FROM target)
            ), inserted AS (
                INSERT INTO {s}.job_log_lines (job_id, line_no, attempt, logged_at, level, category, message, property_keys,
                    property_values, exception, size)
                SELECT t.id, (last_line.line_no + k.n)::integer, k.attempt, k.logged_at, k.level, k.category, k.message,
                    (@property_keys)[k.properties_through - k.property_count + 1 : k.properties_through],
                    (@property_values)[k.properties_through - k.property_count + 1 : k.properties_through],
                    k.exception, k.size
                FROM kept AS k, target AS t, last_line
            )
            UPDATE {s}.jobs AS j
            SET log_size = t.log_size + coalesce((SELECT max(k.size_through) FROM kept AS k), 0)::bigint,
                log_truncated = t.log_truncated OR @truncated OR (SELECT count(*) FROM kept) < cardinality(@sizes)
            FROM target AS t
            WHERE j.id = t.id
            RETURNING j.log_truncated
            """;

        // One row per line in line order, each with the log's mark and size; one row with no line for a job with none,
        // and none for no such job.
        GetJobLog = $"""
            SELECT j.log_truncated, j.log_size, l.attempt, l.logged_at, l.level, l.category, l.message, l.property_keys,
                l.property_values, l.exception
            FROM {s}.jobs AS j
            LEFT JOIN {s}.job_log_lines AS l ON l.job_id = j.id
            WHERE j.id = @id AND j.namespace = @namespace
            ORDER BY l.line_no
            """;

        SetJobProgress = $"""
            UPDATE {s}.jobs
            SET progress = @fraction, progress_message = @message, progress_attempt = attempt, progress_at = now()
            WHERE id = @id AND namespace = @namespace AND state = {processing} AND lease_token = @lease_token
            """;

        var awaiting = Number(JobState.Awaiting);
        var batchConditions = string.Join(", ", Number(ContinuationCondition.OnBatchSucceeded), Number(ContinuationCondition.OnBatchCompleted));
        var batchOpen = Number(BatchState.Open);
        var batchSucceeded = Number(BatchState.Succeeded);
        var batchCompleted = Number(BatchState.Completed);

        // A job has been in its state since its latest transition, or since its creation when it has none.
        string Expired(string alias) => $"""
            {alias}.state IN ({finished})
                AND coalesce(
                    (SELECT t.at FROM {s}.job_transitions AS t WHERE t.job_id = {alias}.id ORDER BY t.id DESC LIMIT 1),
                    {alias}.created_at)
                < now() - CASE {alias}.state
                    WHEN {succeeded} THEN @succeeded_retention
                    WHEN {cancelled} THEN @cancelled_retention
                    ELSE @dead_lettered_retention END
            """;

        // A member of a batch that is open or completed is kept, so the batch can still complete or succeed; removing
        // the batch takes it (RemoveBatches). A batch continuation is no member, and a job whose batch is gone is a
        // member of nothing. A scalar subquery behind CASE, so each member costs one probe of the batches' key: an EXISTS
        // here is planned as a hashed subplan that reads every batch.
        var releasedByBatch = $"""
            CASE WHEN j.batch_id IS NULL OR j.continuation_condition IS NOT NULL THEN true
                ELSE coalesce((SELECT b.state = {batchSucceeded} FROM {s}.batches AS b WHERE b.id = j.batch_id), true) END
            """;
        var expired = $"""
            {Expired("j")}
                AND {releasedByBatch}
            """;

        // One state's expired jobs, oldest finished first, locked as they are found: a walk of job_transitions_finished
        // from the state's oldest transition up to its cutoff, keeping each transition that is its job's latest while the
        // job is still in that state, which is when Expired holds. A job with no transition, which no write leaves, is
        // not found. The limit applies after every filter, so the walk stops at @max_count jobs it locked, or at the
        // cutoff; when no job has expired it reads only the index's edge, however many finished jobs are kept. Each
        // transition's job is checked and locked in a LATERAL subquery, which its row lock keeps the planner from
        // pulling up into a join: as a join, a backlog was planned as a hash join of every job of the state with every
        // expired transition, sorted, millions of rows a batch. The subquery answers at most one row per transition, so
        // the planner expects the walk to stop within the limit and keeps the ordered walk of the index.
        string ExpiredIn(string state, string retention) => $"""
            SELECT k.id, t.at, t.id AS transition_id
            FROM {s}.job_transitions AS t
            CROSS JOIN LATERAL (
                SELECT j.id FROM {s}.jobs AS j
                WHERE j.id = t.job_id AND j.state = {state} AND j.namespace = @namespace
                    AND t.id = (SELECT l.id FROM {s}.job_transitions AS l WHERE l.job_id = j.id ORDER BY l.id DESC LIMIT 1)
                    AND {releasedByBatch}
                LIMIT 1
                FOR UPDATE OF j SKIP LOCKED
            ) AS k
            WHERE t.to_state = {state} AND t.at < now() - {retention}
            ORDER BY t.at, t.id
            LIMIT @max_count
            """;

        // Locks the expired jobs, oldest finished first, skipping those another session holds, so nodes cleaning up at
        // once never take the same job; fewer than @max_count means no more have expired. Each state is walked on its own,
        // as one walk of the three merged in time order is planned as a sort of every expired transition, and the oldest
        // of the three walks' jobs are taken. A job a walk locked that is not taken stays locked only until this
        // transaction ends. A job changed and committed after this statement's snapshot may still look expired by its old
        // history, so RemoveExpiredJobs, a later statement of the same transaction, decides again on what is committed
        // by then.
        LockExpiredJobs = $"""
            WITH succeeded AS MATERIALIZED (
                {ExpiredIn(succeeded, "@succeeded_retention")}
            ), cancelled AS MATERIALIZED (
                {ExpiredIn(cancelled, "@cancelled_retention")}
            ), dead_lettered AS MATERIALIZED (
                {ExpiredIn(deadLettered, "@dead_lettered_retention")}
            )
            SELECT e.id
            FROM (
                SELECT * FROM succeeded
                UNION ALL
                SELECT * FROM cancelled
                UNION ALL
                SELECT * FROM dead_lettered
            ) AS e
            ORDER BY e.at, e.transition_id
            LIMIT @max_count
            """;

        // History goes with each job by its foreign key; index entries are removed by the jobs' ids.
        RemoveExpiredJobs = $"""
            WITH removed AS (
                DELETE FROM {s}.jobs AS j
                WHERE j.id = ANY(@ids) AND j.namespace = @namespace AND {expired}
                RETURNING {JobColumns("j")}
            ), unindexed AS (
                DELETE FROM {s}.job_index AS x
                USING removed
                WHERE x.job_id = lpad(removed.id::text, 19, '0') AND x.namespace = @namespace
            )
            SELECT * FROM removed ORDER BY id
            """;

        var onSuccess = Number(ContinuationCondition.OnSuccess);
        var onFailure = Number(ContinuationCondition.OnFailure);

        // Resolves the awaiting continuations of the given jobs by each one's current state, so running it again, or for
        // a job that is not finished, changes nothing. A continuation it cancels takes its own awaiting continuations
        // with it, all the way down. The parents' write runs as an earlier statement of the same transaction: this one's
        // snapshot is taken after that write locked the parents, so a continuation added under a share lock of a parent
        // (LockContinuationParent) has committed by then and is seen; that needs READ COMMITTED, which takes a snapshot
        // per statement. The continuations are locked root first, as adds lock them, so two cascades through one chain
        // never wait on each other in a cycle. A continuation changed since this snapshot is re-read when its row is
        // locked, and left as it is unless it still awaits.
        ResolveContinuations = $"""
            WITH RECURSIVE parents AS (
                SELECT p.id, p.state FROM {s}.jobs AS p
                WHERE p.id = ANY(@ids) AND p.namespace = @namespace AND p.state IN ({finished})
            ), resolved AS (
                SELECT c.id,
                    CASE WHEN p.state = {cancelled} OR (p.state = {succeeded} AND c.continuation_condition = {onFailure})
                        THEN {cancelled} ELSE {enqueued} END AS to_state,
                    CASE WHEN p.state = {cancelled} THEN {Number(JobTransitionReason.ParentCancelled)}
                        WHEN p.state = {deadLettered} THEN {Number(JobTransitionReason.ParentDeadLettered)}
                        WHEN c.continuation_condition = {onFailure} THEN {Number(JobTransitionReason.ConditionNotMet)}
                        ELSE {Number(JobTransitionReason.ParentSucceeded)} END AS reason,
                    1 AS depth
                FROM parents AS p
                JOIN {s}.jobs AS c ON c.parent_id = lpad(p.id::text, 19, '0')
                WHERE c.state = {awaiting} AND c.continuation_condition IS NOT NULL AND c.namespace = @namespace
                    AND NOT (p.state = {deadLettered} AND c.continuation_condition = {onSuccess})
                UNION ALL
                SELECT c.id, {cancelled}, {Number(JobTransitionReason.ParentCancelled)}, r.depth + 1
                FROM resolved AS r
                JOIN {s}.jobs AS c ON c.parent_id = lpad(r.id::text, 19, '0')
                WHERE r.to_state = {cancelled} AND c.state = {awaiting} AND c.continuation_condition IS NOT NULL
                    AND c.namespace = @namespace
            ), locked AS (
                SELECT j.id
                FROM {s}.jobs AS j
                JOIN resolved AS r ON r.id = j.id
                WHERE j.state = {awaiting}
                ORDER BY r.depth, j.id
                FOR UPDATE OF j
            ), moved AS (
                UPDATE {s}.jobs AS j
                SET state = r.to_state,
                    enqueued_at = CASE WHEN r.to_state = {enqueued} THEN now() ELSE j.enqueued_at END,
                    enqueue_order = CASE WHEN r.to_state = {enqueued} THEN {nextEnqueueOrder} ELSE j.enqueue_order END
                FROM resolved AS r
                JOIN locked AS l ON l.id = r.id
                WHERE j.id = r.id AND j.state = {awaiting}
                RETURNING {JobColumns("j")}, r.reason, r.depth
            ), recorded AS (
                INSERT INTO {s}.job_transitions (job_id, from_state, to_state, at, node, reason)
                SELECT id, {awaiting}, state, now(), @node, reason FROM moved
            )
            SELECT moved.*, CASE WHEN moved.state = {enqueued} THEN pg_notify(@channel, '')::text END AS notified
            FROM moved ORDER BY depth, id
            """;

        // Locks a job about to get a continuation FOR SHARE, with its ancestors while they are awaiting continuations, up
        // to and including the first that is not; a row deleted meanwhile drops out. Every write that could resolve the
        // new continuation, a finish or cancel of one of these jobs, updates or locks that job's row first, so it waits
        // for the add to commit and its resolution then sees the new row. The rows are locked root first, the order in
        // which a cascade reaches them, so an add and a cascade never wait on each other in a cycle. Each row is the
        // latest committed version once locked, so its state stays as read until the add ends.
        LockContinuationParent = $"""
            WITH RECURSIVE chain AS (
                SELECT j.id, j.state, j.continuation_condition, j.parent_id, 0 AS depth
                FROM {s}.jobs AS j
                WHERE j.id = @id AND j.namespace = @namespace
                UNION ALL
                SELECT a.id, a.state, a.continuation_condition, a.parent_id, c.depth + 1
                FROM chain AS c
                JOIN {s}.jobs AS a
                    ON a.id = CASE WHEN c.state = {awaiting} AND c.continuation_condition IS NOT NULL THEN c.parent_id::bigint END
                WHERE a.id < c.id AND a.namespace = @namespace
            )
            SELECT chain.depth, j.state
            FROM chain
            JOIN {s}.jobs AS j ON j.id = chain.id
            ORDER BY chain.depth DESC
            FOR SHARE OF j
            """;

        // Stores a job with no time in the state its caller decided, a continuation's from its parent's, unless an active
        // job holds its key. One row always: the job created, or the holder. With neither, a create of the key that this
        // statement could not see yet won the unique index, and the caller runs the statement again. An earlier job of
        // the caller's transaction, such as an earlier member of a batch, is seen as a holder too. A job that continues
        // another (@continues, which the caller locked in its transaction) takes that job's correlation id, and the one
        // given only when that job has none.
        CreateStoredJob = $"""
            WITH holder AS (
                SELECT j.id
                FROM {s}.jobs AS j
                WHERE @unique_key IS NOT NULL AND j.unique_key = @unique_key AND j.namespace = @namespace AND j.state IN ({active})
                LIMIT 1
            ), job AS (
                INSERT INTO {s}.jobs (name, queue, priority, state, payload, created_at, enqueued_at, enqueue_order,
                    max_attempts, retry_delay_ticks, timeout_ticks, parent_id, trace_parent, trace_state, unique_key, continuation_condition,
                    concurrency_key, rate_limit_key, long_running, batch_id, tags, correlation_id, parameters, namespace)
                SELECT @name, @queue, @priority, @state, @payload, now(),
                    CASE WHEN @state = {enqueued} THEN now() END,
                    CASE WHEN @state = {enqueued} THEN {nextEnqueueOrder} END,
                    @max_attempts, @retry_delay_ticks, @timeout_ticks, @parent_id, @trace_parent, @trace_state, @unique_key, @condition,
                    @concurrency_key, @rate_limit_key, @long_running, @batch_id, @tags,
                    coalesce((SELECT c.correlation_id FROM {s}.jobs AS c WHERE c.id = @continues AND c.namespace = @namespace),
                        @correlation_id),
                    jsonb_object(@parameter_keys, @parameter_values), @namespace
                WHERE NOT EXISTS (SELECT 1 FROM holder)
                ON CONFLICT DO NOTHING
                RETURNING id, state, tags, correlation_id
            ), recorded AS (
                INSERT INTO {s}.job_transitions (job_id, from_state, to_state, at, node, reason)
                SELECT id, NULL, state, now(), @node, @reason FROM job
            ), {IndexCreated("job")}
            SELECT job.id, holder.id, CASE WHEN job.state = {enqueued} THEN pg_notify(@channel, '')::text END AS notified
            FROM (SELECT 1) AS one
            LEFT JOIN job ON true
            LEFT JOIN holder ON true
            """;

        GetThrottle = $"SELECT concurrency_key_max, rate_limit, window_ticks, sliding FROM {s}.throttles WHERE key = @key";

        UpsertThrottle = $"""
            INSERT INTO {s}.throttles (key, concurrency_key_max, rate_limit, window_ticks, sliding)
            VALUES (@key, @concurrency_key_max, @rate_limit, @window_ticks, @sliding)
            ON CONFLICT (key) DO UPDATE SET concurrency_key_max = excluded.concurrency_key_max, rate_limit = excluded.rate_limit,
                window_ticks = excluded.window_ticks, sliding = excluded.sliding
            """;

        DeleteThrottle = $"DELETE FROM {s}.throttles WHERE key = @key";

        DeleteThrottleStarts = $"DELETE FROM {s}.throttle_starts WHERE key = @key";

        GetThrottles = $"SELECT key, concurrency_key_max, rate_limit, window_ticks, sliding FROM {s}.throttles";

        // Stored open with no member yet: its members, written next in the same transaction, carry its id, and
        // SetBatchMembers records how many were created and the state that leaves.
        InsertBatch = $"""
            INSERT INTO {s}.batches (name, state, member_count, created_at, namespace)
            VALUES (@name, {batchOpen}, 0, now(), @namespace)
            RETURNING id
            """;

        SetBatchMembers = $"UPDATE {s}.batches SET state = @state, member_count = @member_count WHERE id = @id AND namespace = @namespace";

        GetBatch = $"SELECT {BatchColumns("b")} FROM {s}.batches AS b WHERE b.id = @id AND b.namespace = @namespace";

        // The ids of the batches of the members @ids names that are finished, by the statement's snapshot; and the
        // batches @batch_ids names, for a member whose row is gone. An array, so each batch is one probe of its key
        // rather than a join the planner may walk the batches' key for.
        var memberBatches = $"""
            ARRAY(SELECT j.batch_id FROM {s}.jobs AS j
                WHERE j.id = ANY(@ids) AND j.namespace = @namespace AND j.batch_id IS NOT NULL AND j.continuation_condition IS NULL
                    AND j.state IN ({finished}))
            """;
        const string GivenBatches = "@batch_ids";

        // Locks the batches a member's write may move, in id order, before MoveBatches decides: so two members finishing
        // at once on two nodes take turns, and the second decides on a snapshot that holds the first's commit. A
        // succeeded batch is final and not locked. Run after the write that moved the member, and after the resolution
        // of its continuations, which keeps the order every write takes its locks in: the member, its continuations,
        // its batch, the batch's continuations.
        string LockBatches(string targets) => $"""
            SELECT b.id FROM {s}.batches AS b
            WHERE b.id = ANY({targets}) AND b.namespace = @namespace AND b.state <> {batchSucceeded}
            ORDER BY b.id
            FOR UPDATE OF b
            """;

        // Moves each batch by its stored members, as BatchRules.Evaluate decides, and enqueues the awaiting batch
        // continuations its new state releases, as BatchRules.Release decides. It runs after LockBatches, so its own
        // snapshot holds every member write committed before the lock was granted. A batch with an unfinished member,
        // the usual case, costs one probe of the members' index by state; one with a dead-lettered or cancelled member,
        // a second; only a batch none of whose stored members is either has its succeeded members counted, to tell a
        // deleted member. The update moves a batch only from the state it was decided from. One row per batch moved,
        // with each continuation it released, or nulls for none. A batch's members and continuations are in its
        // namespace, so they are found by its id alone, which keeps the members' probes on their index.
        string MoveBatches(string targets) => $"""
            WITH decided AS MATERIALIZED (
                SELECT b.id, b.state AS from_state,
                    CASE
                        WHEN EXISTS (
                            SELECT 1 FROM {s}.jobs AS m
                            WHERE m.batch_id = b.id AND m.continuation_condition IS NULL AND m.state IN ({active}))
                            THEN NULL
                        WHEN EXISTS (
                            SELECT 1 FROM {s}.jobs AS m
                            WHERE m.batch_id = b.id AND m.continuation_condition IS NULL AND m.state IN ({deadLettered}, {cancelled}))
                            THEN CASE WHEN b.state = {batchOpen} THEN {batchCompleted} END
                        WHEN (
                            SELECT count(*) FROM {s}.jobs AS m
                            WHERE m.batch_id = b.id AND m.continuation_condition IS NULL AND m.state = {succeeded}) = b.member_count
                            THEN {batchSucceeded}
                        WHEN b.state = {batchOpen} THEN {batchCompleted}
                    END AS to_state
                FROM {s}.batches AS b
                WHERE b.id = ANY({targets}) AND b.namespace = @namespace AND b.state <> {batchSucceeded}
            ), moved AS (
                UPDATE {s}.batches AS b
                SET state = d.to_state
                FROM decided AS d
                WHERE b.id = d.id AND d.to_state IS NOT NULL AND b.state = d.from_state
                RETURNING {BatchColumns("b")}
            ), released AS (
                UPDATE {s}.jobs AS c
                SET state = {enqueued}, enqueued_at = now(), enqueue_order = {nextEnqueueOrder}
                FROM moved
                WHERE c.batch_id = moved.id AND c.state = {awaiting} AND c.continuation_condition IN ({batchConditions})
                    AND (moved.state = {batchSucceeded} OR c.continuation_condition = {Number(ContinuationCondition.OnBatchCompleted)})
                RETURNING {JobColumns("c")},
                    CASE WHEN moved.state = {batchSucceeded} THEN {Number(JobTransitionReason.BatchSucceeded)}
                        ELSE {Number(JobTransitionReason.BatchCompleted)} END AS reason
            ), recorded AS (
                INSERT INTO {s}.job_transitions (job_id, from_state, to_state, at, node, reason)
                SELECT id, {awaiting}, {enqueued}, now(), @node, reason FROM released
            )
            SELECT {BatchColumns("moved")}, released.*,
                CASE WHEN released.id IS NOT NULL THEN pg_notify(@channel, '')::text END AS notified
            FROM moved
            LEFT JOIN released ON released.batch_id = moved.id
            ORDER BY moved.id, released.id
            """;

        LockMemberBatches = LockBatches(memberBatches);
        MoveMemberBatches = MoveBatches(memberBatches);
        LockGivenBatches = LockBatches(GivenBatches);
        MoveGivenBatches = MoveBatches(GivenBatches);

        // Cancels the awaiting continuations of the jobs @parent_ids names and of the batches @batch_ids names that are no
        // longer stored, run after the write that removed them in the same transaction; one still stored, such as a
        // processing job a delete left, keeps its continuations. A job's continuations get reason ParentRemoved and a
        // batch's BatchRemoved; those below them go with them, with ParentCancelled, all the way down, as
        // ResolveContinuations cancels. The removing write locked every root first (a removed job, or for a batch its
        // awaiting continuations), and an add locks the root of its chain, so this snapshot holds every continuation
        // added before. The continuations are locked root first, as there. Each row carries the job or batch whose
        // removal reached it. The indexes of awaiting continuations are probed once per removed job or batch, and once
        // per continuation cancelled below: the removed ones go in as an array, and the step down is a lateral subquery
        // that OFFSET 0 keeps the planner from turning into a join, which it plans as a walk of the whole index. Whether
        // a job or batch is gone is a scalar subquery, one key probe each: a NOT EXISTS is planned as an anti-join that
        // reads the whole table.
        CancelOrphanedContinuations = $"""
            WITH RECURSIVE roots AS (
                SELECT c.id, {Number(JobTransitionReason.ParentRemoved)} AS reason, c.parent_id::bigint AS root_job, NULL::bigint AS root_batch
                FROM {s}.jobs AS c
                WHERE c.parent_id = ANY(ARRAY(
                        SELECT lpad(r.parent::text, 19, '0') FROM unnest(@parent_ids) AS r(parent)
                        WHERE (SELECT p.id FROM {s}.jobs AS p WHERE p.id = r.parent AND p.namespace = @namespace) IS NULL))
                    AND c.state = {awaiting} AND c.continuation_condition IS NOT NULL AND c.namespace = @namespace
                UNION ALL
                SELECT c.id, {Number(JobTransitionReason.BatchRemoved)}, NULL::bigint, c.batch_id
                FROM {s}.jobs AS c
                WHERE c.batch_id = ANY(ARRAY(
                        SELECT r.batch FROM unnest(@batch_ids) AS r(batch)
                        WHERE (SELECT b.id FROM {s}.batches AS b WHERE b.id = r.batch AND b.namespace = @namespace) IS NULL))
                    AND c.state = {awaiting} AND c.continuation_condition IN ({batchConditions}) AND c.namespace = @namespace
            ), cancelled AS (
                SELECT id, reason, root_job, root_batch, 1 AS depth FROM roots
                UNION ALL
                SELECT c.id, {Number(JobTransitionReason.ParentCancelled)}, r.root_job, r.root_batch, r.depth + 1
                FROM cancelled AS r
                CROSS JOIN LATERAL (
                    SELECT c.id FROM {s}.jobs AS c
                    WHERE c.parent_id = lpad(r.id::text, 19, '0') AND c.state = {awaiting} AND c.continuation_condition IS NOT NULL
                        AND c.namespace = @namespace
                    OFFSET 0) AS c
            ), locked AS (
                SELECT j.id
                FROM {s}.jobs AS j
                JOIN cancelled AS r ON r.id = j.id
                WHERE j.state = {awaiting}
                ORDER BY r.depth, j.id
                FOR UPDATE OF j
            ), moved AS (
                UPDATE {s}.jobs AS j
                SET state = {cancelled}
                FROM cancelled AS r
                JOIN locked AS l ON l.id = r.id
                WHERE j.id = r.id AND j.state = {awaiting}
                RETURNING {JobColumns("j")}, r.reason, r.depth, r.root_job, r.root_batch
            ), recorded AS (
                INSERT INTO {s}.job_transitions (job_id, from_state, to_state, at, node, reason)
                SELECT id, {awaiting}, {cancelled}, now(), @node, reason FROM moved
            )
            SELECT * FROM moved ORDER BY depth, id
            """;

        // Picks the batches removal takes next and locks them with their stored members, skipping any row another
        // session holds: removal locks a batch before its members, the reverse of every other write, so it never waits
        // for one. A batch qualifies when it is no longer open, is not one of @skipped, and every stored member has been
        // finished for longer than its state's retention, by this snapshot; RemoveBatches decides again once the rows are
        // locked. Of those, lowest id first, whole batches are taken while their members stay within @max_count, the
        // first however many it has, and only those are locked. One row per batch taken: how many members it has by this
        // snapshot, whether its row was locked, and the members locked; a batch whose row or one of whose members was
        // skipped, or deleted since, cannot be removed now, and the caller picks again without it.
        LockRemovableBatches = $"""
            WITH candidate AS (
                SELECT b.id
                FROM {s}.batches AS b
                WHERE b.state <> {batchOpen} AND b.namespace = @namespace AND b.id <> ALL(@skipped)
                    AND NOT EXISTS (
                        SELECT 1 FROM {s}.jobs AS m
                        WHERE m.batch_id = b.id AND m.continuation_condition IS NULL AND NOT ({Expired("m")}))
                ORDER BY b.id
                LIMIT @max_count
            ), counted AS MATERIALIZED (
                SELECT c.id,
                    (SELECT count(*) FROM {s}.jobs AS m WHERE m.batch_id = c.id AND m.continuation_condition IS NULL) AS stored
                FROM candidate AS c
            ), taken AS (
                SELECT r.id, r.stored
                FROM (
                    SELECT id, stored, row_number() OVER (ORDER BY id) AS position, sum(stored) OVER (ORDER BY id) AS running
                    FROM counted
                ) AS r
                WHERE r.position = 1 OR r.running <= @max_count
            ), locked AS (
                SELECT b.id
                FROM {s}.batches AS b
                WHERE b.id = ANY(ARRAY(SELECT id FROM taken)) AND b.namespace = @namespace AND b.state <> {batchOpen}
                ORDER BY b.id
                FOR UPDATE OF b SKIP LOCKED
            ), members AS (
                SELECT m.id, m.batch_id
                FROM {s}.jobs AS m
                JOIN locked AS l ON m.batch_id = l.id
                WHERE m.continuation_condition IS NULL
                ORDER BY m.id
                FOR UPDATE OF m SKIP LOCKED
            )
            SELECT t.id, t.stored, l.id IS NOT NULL, array_remove(array_agg(members.id ORDER BY members.id), NULL)
            FROM taken AS t
            LEFT JOIN locked AS l ON l.id = t.id
            LEFT JOIN members ON members.batch_id = t.id
            GROUP BY t.id, t.stored, l.id
            ORDER BY t.id
            """;

        // Locks the awaiting continuations of the batches about to be removed, so an add below one of them either has
        // committed before CancelOrphanedContinuations takes its snapshot, or waits for the removal.
        LockBatchContinuations = $"""
            SELECT c.id FROM {s}.jobs AS c
            WHERE c.batch_id = ANY(@batch_ids) AND c.state = {awaiting} AND c.continuation_condition IN ({batchConditions})
                AND c.namespace = @namespace
            ORDER BY c.id
            FOR UPDATE OF c
            """;

        // Removes the batches @batch_ids names that still qualify by this snapshot, taken once every row is locked, so a
        // member requeued meanwhile keeps its batch; each with its stored members, their history by its foreign key and
        // their index entries. Every stored member is locked: LockRemovableBatches locked all a batch had, and a batch
        // gains none. One row per batch removed with each member removed with it, or nulls for none.
        RemoveBatches = $"""
            WITH removable AS (
                SELECT {BatchColumns("b")}
                FROM {s}.batches AS b
                WHERE b.id = ANY(@batch_ids) AND b.namespace = @namespace AND b.state <> {batchOpen}
                    AND NOT EXISTS (
                        SELECT 1 FROM {s}.jobs AS m
                        WHERE m.batch_id = b.id AND m.continuation_condition IS NULL AND NOT ({Expired("m")}))
            ), removed_batches AS (
                DELETE FROM {s}.batches AS b
                USING removable AS r
                WHERE b.id = r.id
            ), removed AS (
                DELETE FROM {s}.jobs AS j
                USING removable AS r
                WHERE j.batch_id = r.id AND j.continuation_condition IS NULL
                RETURNING {JobColumns("j")}
            ), unindexed AS (
                DELETE FROM {s}.job_index AS x
                USING removed
                WHERE x.job_id = lpad(removed.id::text, 19, '0') AND x.namespace = @namespace
            )
            SELECT {BatchColumns("r")}, removed.*
            FROM removable AS r
            LEFT JOIN removed ON removed.batch_id = r.id
            ORDER BY r.id, removed.id
            """;

        var activeKey = Number(ApiKeyState.Active);

        // With no conflict target, the insert gives way to a key of the namespace that holds either the name (the primary
        // key) or the hash (the unique constraint), and waits for a concurrent insert of either to commit before it
        // decides, so of several creates exactly one stores its key.
        CreateApiKey = $"""
            INSERT INTO {s}.api_keys (namespace, name, key_hash, scope, created_by, dashboard, created_at, expires_at, state)
            VALUES (@namespace, @name, @key_hash, @scope, @created_by, @dashboard, @created_at, @expires_at, {activeKey})
            ON CONFLICT DO NOTHING
            """;

        FindApiKey = $"""
            SELECT {ApiKeyColumns} FROM {s}.api_keys
            WHERE namespace = @namespace AND key_hash = @key_hash
            """;

        GetApiKeys = $"""
            SELECT {ApiKeyColumns} FROM {s}.api_keys
            WHERE namespace = @namespace
            ORDER BY name
            """;

        // Read through api_keys_by_dashboard from the cursor, so no other dashboard's key is read.
        GetApiKeyPage = $"""
            SELECT {ApiKeyColumns} FROM {s}.api_keys
            WHERE namespace = @namespace AND dashboard = @dashboard AND name > coalesce(@after, '')
            ORDER BY name
            LIMIT @max_count
            """;

        // One probe of the primary key.
        FindApiKeyByName = $"""
            SELECT {ApiKeyColumns} FROM {s}.api_keys
            WHERE namespace = @namespace AND name = @name
            """;

        // One row: the outcome. The update waits for a concurrent revoke or expiry of the key and then judges its state
        // again, so only one of them changes an active key. Both parts read one snapshot, so a key the update could not
        // see is not found either.
        RevokeApiKey = $"""
            WITH revoked AS (
                UPDATE {s}.api_keys SET state = {Number(ApiKeyState.Revoked)}
                WHERE namespace = @namespace AND name = @name AND state = {activeKey}
                RETURNING 1
            )
            SELECT CASE
                WHEN EXISTS (SELECT 1 FROM revoked) THEN {Number(ApiKeyRevocationOutcome.Revoked)}
                WHEN EXISTS (SELECT 1 FROM {s}.api_keys WHERE namespace = @namespace AND name = @name)
                    THEN {Number(ApiKeyRevocationOutcome.NotActive)}
                ELSE {Number(ApiKeyRevocationOutcome.NotFound)} END
            """;

        ExpireApiKeys = $"""
            UPDATE {s}.api_keys SET state = {Number(ApiKeyState.Expired)}
            WHERE namespace = @namespace AND state = {activeKey} AND expires_at <= @now
            """;

        // The primary key is the only constraint, so the insert gives way to a stored sample of the node and time alone.
        WriteNodeSample = $"""
            INSERT INTO {s}.node_samples
                (namespace, node, taken_at, cpu, working_set, gc_heap, thread_pool_queue, in_flight, concurrency, worker_utilisation)
            VALUES (@namespace, @node, @taken_at, @cpu, @working_set, @gc_heap, @thread_pool_queue, @in_flight, @concurrency, @worker_utilisation)
            ON CONFLICT DO NOTHING
            """;

        GetNodeSamples = $"""
            SELECT {NodeSampleColumns} FROM {s}.node_samples
            WHERE namespace = @namespace AND taken_at >= @since
            ORDER BY node, taken_at
            """;

        // One range of the primary key per node, from @since.
        GetSamplesOfNodes = $"""
            SELECT s.* FROM unnest(@nodes) AS n(node)
            CROSS JOIN LATERAL (
                SELECT {NodeSampleColumns} FROM {s}.node_samples AS t
                WHERE t.namespace = @namespace AND t.node = n.node AND t.taken_at >= @since
                ORDER BY t.taken_at
            ) AS s
            ORDER BY s.node, s.taken_at
            """;

        // The samples are locked oldest first, passing over the ones a concurrent removal holds, so of removals at once
        // each deletes its own and counts only those. A sample is never updated, so its ctid names it until it is deleted.
        RemoveNodeSamples = $"""
            DELETE FROM {s}.node_samples
            WHERE ctid = ANY(ARRAY(
                SELECT ctid FROM {s}.node_samples
                WHERE namespace = @namespace AND taken_at < @before
                ORDER BY taken_at
                LIMIT @max_count
                FOR UPDATE SKIP LOCKED))
            """;

        // A record is three statements of one batch, so one implicit transaction: the namespace's launches lock, then the
        // insert, then the removal, each a statement of its own so that it reads what the record before it committed.
        TakeLaunchesLock = "SELECT pg_advisory_xact_lock(@launches_key)";

        InsertLaunch = $"""
            INSERT INTO {s}.launches (namespace, kind, job_name, job_id, recurring_job_name, launched_by, launched_at)
            VALUES (@namespace, @kind, @job_name, @job_id, @recurring_job_name, @launched_by, @launched_at)
            RETURNING id
            """;

        // The launch @keep places from the newest, and every older one: none when the namespace holds no more than @keep.
        PruneLaunches = $"""
            DELETE FROM {s}.launches
            WHERE namespace = @namespace
                AND id <= (SELECT id FROM {s}.launches WHERE namespace = @namespace ORDER BY id DESC OFFSET @keep LIMIT 1)
            """;

        GetLaunches = $"""
            SELECT {LaunchColumns} FROM {s}.launches
            WHERE namespace = @namespace
            ORDER BY id DESC
            LIMIT @max_count
            """;

        // The namespace's first tag past the one given, found through job_index's key, which skips the given tag's entries.
        string NextTag(string previous) => $"""
            SELECT x.value FROM {s}.job_index AS x
            WHERE x.index_name = '{IJobIndex.TagIndex}' AND x.value > {previous} AND x.namespace = @namespace
            ORDER BY x.value
            LIMIT 1
            """;

        // The page's tags are found one at a time, each by NextTag from the one before, so the page reads no entry of a tag
        // outside it; one more tells whether a tag follows, and is not counted. Each page tag's entries are then walked
        // through the key and each entry's job probed by its key: the LIMIT keeps the probe from becoming a join, which
        // for a common tag the planner may run as a scan of jobs. Entries are the namespace's by their own column, as
        // CountIndex counts them; an entry whose job is gone counts in jobs alone.
        GetTagSummaries = $"""
            WITH RECURSIVE tags (tag, position) AS (
                SELECT ({NextTag("coalesce(@after, '')")}), 1
                UNION ALL
                SELECT ({NextTag("tags.tag")}), tags.position + 1
                FROM tags
                WHERE tags.tag IS NOT NULL AND tags.position <= @size
            )
            SELECT tags.tag, counts.jobs, counts.succeeded, counts.dead_lettered
            FROM tags
            CROSS JOIN LATERAL (
                SELECT count(*) AS jobs,
                    count(*) FILTER (WHERE j.state = {succeeded}) AS succeeded,
                    count(*) FILTER (WHERE j.state = {deadLettered}) AS dead_lettered
                FROM {s}.job_index AS x
                LEFT JOIN LATERAL (
                    SELECT j.state FROM {s}.jobs AS j
                    WHERE j.id = {StoreIdOf("x.job_id")} AND j.namespace = @namespace
                    LIMIT 1
                ) AS j ON true
                WHERE x.index_name = '{IJobIndex.TagIndex}' AND x.value = tags.tag AND x.namespace = @namespace
                    AND tags.position <= @size
            ) AS counts
            WHERE tags.tag IS NOT NULL
            ORDER BY tags.position
            """;

        // The keys are the settings' and those the processing jobs of every namespace hold, in ordinal order (OrdinalKey),
        // so the read is bounded by the settings and the processing jobs. Running counts every namespace's holders, as a
        // claim judges the Max; holders and waiting are the namespace's. The waiting jobs are found through
        // jobs_enqueued_concurrency_key, which leads with the key: a key's waiting jobs of every namespace are read.
        GetThrottleKeys = $"""
            WITH keys AS (
                SELECT k.key
                FROM (
                    SELECT t.key FROM {s}.throttles AS t
                    UNION
                    SELECT j.concurrency_key FROM {s}.jobs AS j WHERE j.state = {processing} AND j.concurrency_key IS NOT NULL
                ) AS k
                WHERE @after IS NULL OR {OrdinalKey("k.key")} > {OrdinalKey("@after")}
                ORDER BY {OrdinalKey("k.key")}
                LIMIT @max_count
            )
            SELECT keys.key, t.concurrency_key_max, t.rate_limit, t.window_ticks, t.sliding,
                (SELECT count(*) FROM {s}.jobs AS r WHERE r.state = {processing} AND r.concurrency_key = keys.key) AS running,
                ARRAY(
                    SELECT h.id FROM {s}.jobs AS h
                    WHERE h.state = {processing} AND h.concurrency_key = keys.key AND h.namespace = @namespace
                    ORDER BY h.id
                    LIMIT {ThrottleKeyState.MaxListedHolders}
                ) AS holders,
                waiting.count, waiting.since
            FROM keys
            LEFT JOIN {s}.throttles AS t ON t.key = keys.key
            CROSS JOIN LATERAL (
                SELECT count(*) AS count, min(e.enqueued_at) AS since
                FROM {s}.jobs AS e
                WHERE e.state = {enqueued} AND e.namespace = @namespace AND e.concurrency_key = keys.key
            ) AS waiting
            ORDER BY {OrdinalKey("keys.key")}
            """;
    }

    /// <summary>The table that holds the schema version, for a check that it exists.</summary>
    public string StoreStateTable { get; }

    /// <summary>The recurring jobs' table, for a check that it exists.</summary>
    public string RecurringJobsTable { get; }

    public string StoredVersion { get; }

    public string CreateJob { get; }

    /// <summary><see cref="CreateJob"/> for a statement run in the application's own transaction: the holder is not locked.</summary>
    public string CreateJobInTransaction { get; }

    public string CreateJobs { get; }

    public string GetJob { get; }

    public string PromoteDueJobs { get; }

    public string TakeControlsShared { get; }

    public string TakeControlsExclusive { get; }

    public string TakeConcurrencyLimitsIfLimited { get; }

    public string HasClaimableJob { get; }

    public string ClaimJob { get; }

    public string ClaimUnthrottledJob { get; }

    public string TakeConcurrencyLimitsIfLimitedForJob { get; }

    public string ClaimJobById { get; }

    public string RenewLease { get; }

    public string MarkJobSucceeded { get; }

    public string MarkJobSucceededWithResult { get; }

    public string GetJobResult { get; }

    public string MarkJobFailed { get; }

    public string GetJobHistory { get; }

    public string RecoverExpiredLeases { get; }

    public string ReleaseJob { get; }

    public string CancelJob { get; }

    public string GetCancellationRequests { get; }

    public string MarkJobCancelled { get; }

    public string RecordDetachment { get; }

    public string RequeueJob { get; }

    /// <summary><see cref="QueryDeadLetteredJobs"/> for one tag, driven by the tag's index entries.</summary>
    public string QueryDeadLetteredJobsByTag { get; }

    public string DeleteJob { get; }

    public string NotifyWork { get; }

    public string GetQueue { get; }

    public string UpsertQueue { get; }

    public string DeleteQueue { get; }

    public string SetMaintenance { get; }

    public string GetProcessingControls { get; }

    public string RecordHeartbeat { get; }

    public string RecordNodeStopped { get; }

    public string ReturnUnroutableJobs { get; }

    public string LockNodesAgainstHeartbeats { get; }

    public string MarkUnroutableJobs { get; }

    public string GetNodes { get; }

    /// <summary>
    /// The nodes after <c>@after</c> (null for the first) of the namespace and of a release before namespaces, by node in
    /// byte order, at most <c>@max_count</c>, in <see cref="GetNodes"/>'s columns.
    /// </summary>
    public string GetNodePage { get; }

    /// <summary>
    /// The namespace's nodes after <c>@after</c> (null for the first) with a heartbeat at or after <c>@heartbeat_since</c>
    /// or a sample at or after <c>@sample_since</c> (null for none), by node in byte order, at most <c>@max_count</c>: each
    /// node, then its record in <see cref="GetNodes"/>'s other columns, null for a node without one.
    /// </summary>
    public string GetSeenNodePage { get; }

    /// <summary>The latest heartbeat of the namespace's nodes, and of those of a release before namespaces when <c>@unnamed</c>; null for none.</summary>
    public string GetLatestHeartbeat { get; }

    public string GetSchedulingLag { get; }

    public string GetQueueDepths { get; }

    /// <summary>
    /// The queues after <c>@after</c> (null for the first) in byte order, at most <c>@max_count</c>, that hold an enqueued
    /// job of the namespace or have a setting: each queue, its enqueued jobs of the namespace, whether it is paused and
    /// its limit.
    /// </summary>
    public string GetQueuePage { get; }

    public string GetJobCounts { get; }

    /// <summary><see cref="QueryJobs"/> filtered by a tag or a correlation id, driven by that value's index entries.</summary>
    public string QueryJobsByIndex { get; }

    public string GetRecurringJobs { get; }

    public string AddRecurringJob { get; }

    /// <summary>The namespace that holds a recurring job's name, for an add that found the name taken.</summary>
    public string RecurringJobNamespace { get; }

    public string ReplaceRecurringJob { get; }

    public string RemoveRecurringJob { get; }

    public string GetDueRecurringJobs { get; }

    /// <summary>The namespace's recurring jobs after <c>@after</c> (null for the first), by name in byte order, at most <c>@max_count</c>.</summary>
    public string GetRecurringJobPage { get; }

    /// <summary>The namespace's recurring job named <c>@name</c>, in <see cref="GetRecurringJobPage"/>'s columns; no row for none.</summary>
    public string GetRecurringJob { get; }

    public string TakeOccurrencesLock { get; }

    public string GetOpenOccurrences { get; }

    public string InsertOccurrence { get; }

    public string GetWaitingOccurrenceJob { get; }

    public string StartOccurrence { get; }

    public string SkipWaitingOccurrences { get; }

    public string GetNamesWithWaitingOccurrences { get; }

    public string RecurringJobExists { get; }

    public string GetOccurrences { get; }

    public string GetLatestOccurrences { get; }

    public string GetLastOutcome { get; }

    /// <summary>The outcomes of the names <c>@names</c> held by the namespace, in <see cref="GetLastOutcome"/>'s columns and then the name.</summary>
    public string GetLastOutcomes { get; }

    public string InsertMiss { get; }

    public string GetMisses { get; }

    public string RemoveExpiredMisses { get; }

    public string AddIndexEntry { get; }

    /// <summary>Adds a tag to a job its attempt holds, with the tag's index entry, in one statement.</summary>
    public string AddJobTag { get; }

    public string RemoveIndexEntry { get; }

    /// <summary>Locks a job's row while the given lease holds it; the first statement of an append to its log.</summary>
    public string LockHeldJob { get; }

    /// <summary>Appends the lines that fit to a job's log, the second statement of an append, after <see cref="LockHeldJob"/>.</summary>
    public string AppendJobLog { get; }

    public string GetJobLog { get; }

    public string SetJobProgress { get; }

    public string QueryIndex { get; }

    public string CountIndex { get; }

    /// <summary>Locks the expired jobs, oldest finished first, for <see cref="RemoveExpiredJobs"/>, in the same transaction.</summary>
    public string LockExpiredJobs { get; }

    public string RemoveExpiredJobs { get; }

    /// <summary>
    /// Resolves the awaiting continuations of the jobs <c>@ids</c> names, run after the write that finished them in the
    /// same transaction.
    /// </summary>
    public string ResolveContinuations { get; }

    /// <summary>Locks a continuation's parent and its awaiting ancestors before the continuation is stored.</summary>
    public string LockContinuationParent { get; }

    /// <summary>Stores a continuation or a chain step in the state its caller decided.</summary>
    public string CreateStoredJob { get; }

    public string GetThrottle { get; }

    public string UpsertThrottle { get; }

    public string DeleteThrottle { get; }

    /// <summary>Forgets a key's recorded starts, when its rate limit is removed.</summary>
    public string DeleteThrottleStarts { get; }

    /// <summary>Every throttle key's settings, in no order.</summary>
    public string GetThrottles { get; }

    /// <summary>Stores a new batch, open and with no member counted yet, in the caller's transaction.</summary>
    public string InsertBatch { get; }

    /// <summary>Records how many members a new batch was created with and the state that leaves it in.</summary>
    public string SetBatchMembers { get; }

    public string GetBatch { get; }

    /// <summary>Locks the batches of the finished members <c>@ids</c> names, for <see cref="MoveMemberBatches"/>.</summary>
    public string LockMemberBatches { get; }

    /// <summary>Moves the batches of the finished members <c>@ids</c> names, after <see cref="LockMemberBatches"/>.</summary>
    public string MoveMemberBatches { get; }

    /// <summary>Locks the batches <c>@batch_ids</c> names, for <see cref="MoveGivenBatches"/>.</summary>
    public string LockGivenBatches { get; }

    /// <summary>Moves the batches <c>@batch_ids</c> names, after <see cref="LockGivenBatches"/>.</summary>
    public string MoveGivenBatches { get; }

    /// <summary>
    /// Cancels the awaiting continuations of the removed jobs <c>@parent_ids</c> and removed batches <c>@batch_ids</c>
    /// name, run after the removal in the same transaction.
    /// </summary>
    public string CancelOrphanedContinuations { get; }

    /// <summary>Locks the batches retention removes next, with their stored members, for <see cref="RemoveBatches"/>.</summary>
    public string LockRemovableBatches { get; }

    /// <summary>Locks the awaiting batch continuations of the batches <c>@batch_ids</c> names.</summary>
    public string LockBatchContinuations { get; }

    /// <summary>Removes the locked batches that still qualify, with their stored members.</summary>
    public string RemoveBatches { get; }

    /// <summary>Stores an active API key unless the namespace holds its name or its hash; one row affected when it did.</summary>
    public string CreateApiKey { get; }

    /// <summary>The namespace's API key with the hash <c>@key_hash</c>, in <see cref="ApiKeyColumns"/>; no row for none.</summary>
    public string FindApiKey { get; }

    /// <summary>The namespace's API keys in <see cref="ApiKeyColumns"/>, by name in byte order.</summary>
    public string GetApiKeys { get; }

    /// <summary>
    /// The namespace's API keys of the dashboard <c>@dashboard</c> after <c>@after</c> (null for the first) in
    /// <see cref="ApiKeyColumns"/>, by name, at most <c>@max_count</c>.
    /// </summary>
    public string GetApiKeyPage { get; }

    /// <summary>The namespace's API key named <c>@name</c>, in <see cref="ApiKeyColumns"/>; no row for none.</summary>
    public string FindApiKeyByName { get; }

    /// <summary>Revokes the API key <c>@name</c> when it is active; one row with the <see cref="ApiKeyRevocationOutcome"/> as a number.</summary>
    public string RevokeApiKey { get; }

    /// <summary>Marks the namespace's active API keys whose expiry is at or before <c>@now</c> expired; the rows affected count them.</summary>
    public string ExpireApiKeys { get; }

    /// <summary>Stores a node sample unless the namespace holds one of its node and time; nothing else changes.</summary>
    public string WriteNodeSample { get; }

    /// <summary>The namespace's samples taken at or after <c>@since</c>, in <see cref="NodeSampleColumns"/>, by node in byte order and then time.</summary>
    public string GetNodeSamples { get; }

    /// <summary><see cref="GetNodeSamples"/> of the nodes <c>@nodes</c> only.</summary>
    public string GetSamplesOfNodes { get; }

    /// <summary>Removes up to <c>@max_count</c> of the namespace's samples taken before <c>@before</c>; the rows affected count them.</summary>
    public string RemoveNodeSamples { get; }

    /// <summary>Takes the transaction's advisory lock <c>@launches_key</c>, the namespace's launches lock.</summary>
    public string TakeLaunchesLock { get; }

    /// <summary>Stores a launch in the namespace; one row, its id.</summary>
    public string InsertLaunch { get; }

    /// <summary>Removes the namespace's launches other than the newest <c>@keep</c> by id.</summary>
    public string PruneLaunches { get; }

    /// <summary>The namespace's newest <c>@max_count</c> launches in <see cref="LaunchColumns"/>, newest first.</summary>
    public string GetLaunches { get; }

    /// <summary>
    /// The namespace's tags after <c>@after</c> (null for the first), in byte order: up to <c>@size</c> rows of tag,
    /// entries, succeeded and dead-lettered jobs, then one more tag, whose counts are not read, when another follows.
    /// </summary>
    public string GetTagSummaries { get; }

    /// <summary>
    /// The throttle keys after <c>@after</c> (null for the first), ordinally, at most <c>@max_count</c>: each key, its
    /// settings, how many processing jobs of every namespace hold it, the namespace's first holders' ids, and how many of
    /// the namespace's enqueued jobs wait for it and since when.
    /// </summary>
    public string GetThrottleKeys { get; }

    /// <summary>
    /// The jobs list for the criteria of <paramref name="query"/> other than a tag and a correlation id, newest first: up
    /// to <c>@size</c> jobs of the namespace below <c>@after_id</c> when <paramref name="afterId"/>, of the state
    /// <c>@state</c>, the name <c>@name</c> (one name) or one of <c>@names</c> (several), the queue <c>@queue</c>, the
    /// parent <c>@parent_id</c> and created from <c>@from</c> and before <c>@before</c>, each only where the query gives
    /// it.
    /// </summary>
    /// <remarks>
    /// The statement names only the criteria given, each as a plain comparison, so the planner can seek the index that
    /// serves it, whether it plans the statement for its values or, once prepared, for any: <c>@x IS NULL OR col = @x</c>
    /// can be neither. The values stay parameters, and the text is one of a closed set. With statistics the planner picks
    /// the index of the criterion that matches fewest jobs and filters the others: a common value walks jobs_pkey from
    /// the cursor and stops at the page's end. The planner expects a creation time range's jobs spread over the ids, but
    /// ids rise with creation time, so a walk of jobs_pkey filtered on a range far back passed every newer job; where no
    /// other index serves the page, it is composed so that no such walk can be chosen. Several names, unless a parent is
    /// given, are each walked through jobs_by_name from the cursor, a page at most, and merged. A creation time range with
    /// no parent, name, queue or state is read as the ids of the jobs created in it, from jobs_by_created alone, and
    /// those below the cursor are sorted, so the reads are bounded by the range, never by jobs outside it: a broad range
    /// reads every job in it.
    /// </remarks>
    public string QueryJobs(JobQuery query, int nameCount, bool afterId)
    {
        ArgumentNullException.ThrowIfNull(query);
        var created = query.CreatedFrom is not null || query.CreatedBefore is not null;
        if (created && query.ParentId is null && nameCount == 0 && query.Queue is null && query.State is null)
        {
            return QueryJobsCreatedIn(query, afterId);
        }

        var byNames = nameCount > 1 && query.ParentId is null;
        var filters = new List<string> { "j.namespace = @namespace" };
        if (afterId)
        {
            filters.Add("j.id < @after_id");
        }

        if (query.State is not null)
        {
            filters.Add("j.state = @state");
        }

        if (byNames)
        {
            filters.Add("j.name = n.name");
        }
        else
        {
            AddNames(filters, nameCount);
        }

        if (query.Queue is not null)
        {
            filters.Add("j.queue = @queue");
        }

        if (query.ParentId is not null)
        {
            filters.Add("j.parent_id = @parent_id");
        }

        AddRange(filters, "j.created_at", query.CreatedFrom is not null, query.CreatedBefore is not null);
        var page = $"""
            SELECT {SummaryColumns("j")}
            FROM {_schema}.jobs AS j
            WHERE {string.Join("\n    AND ", filters)}
            ORDER BY j.id DESC
            LIMIT @size
            """;
        return byNames
            ? $"""
                SELECT p.*
                FROM (SELECT DISTINCT x FROM unnest(@names) AS x) AS n (name)
                CROSS JOIN LATERAL ({page}) AS p
                ORDER BY p.id DESC
                LIMIT @size
                """
            : page;
    }

    /// <summary>
    /// The jobs list for a creation time range alone, below <c>@after_id</c> when <paramref name="afterId"/>. OFFSET 0
    /// keeps the cursor and the order out of the range's read, so the planner cannot walk jobs_pkey instead.
    /// </summary>
    private string QueryJobsCreatedIn(JobQuery query, bool afterId)
    {
        var range = new List<string> { "c.namespace = @namespace" };
        AddRange(range, "c.created_at", query.CreatedFrom is not null, query.CreatedBefore is not null);
        var below = afterId ? "WHERE r.id < @after_id" : string.Empty;
        return $"""
            SELECT {SummaryColumns("j")}
            FROM {_schema}.jobs AS j
            WHERE j.id = ANY(ARRAY(
                SELECT r.id FROM (
                    SELECT c.id FROM {_schema}.jobs AS c
                    WHERE {string.Join(" AND ", range)}
                    OFFSET 0
                ) AS r
                {below}
                ORDER BY r.id DESC
                LIMIT @size))
            ORDER BY j.id DESC
            """;
    }

    /// <summary>
    /// The dead-lettered jobs of the namespace <paramref name="query"/> matches, for a query without a tag, oldest id
    /// first: up to <c>@size</c> above <c>@after_id</c> when <paramref name="afterId"/>, of the name <c>@name</c> (one
    /// name) or one of <c>@names</c> (several), the queue <c>@queue</c>, and dead-lettered from <c>@from</c> and before
    /// <c>@before</c>, each only where the query gives it.
    /// </summary>
    /// <remarks>
    /// Composed as <see cref="QueryJobs"/> is, and for the same reason: the page is a walk of jobs_by_state's dead
    /// letters from the cursor, or of a rare name's or queue's entries. A dead-lettered job's latest transition is the one
    /// into DeadLettered; it is read only for a time bound, which is judged on each dead letter walked.
    /// </remarks>
    public string QueryDeadLetteredJobs(DeadLetterQuery query, int nameCount, bool afterId)
    {
        ArgumentNullException.ThrowIfNull(query);
        var filters = new List<string> { $"j.namespace = @namespace AND j.state = {Number(JobState.DeadLettered)}" };
        if (afterId)
        {
            filters.Add("j.id > @after_id");
        }

        AddNames(filters, nameCount);
        if (query.Queue is not null)
        {
            filters.Add("j.queue = @queue");
        }

        var timed = query.DeadLetteredFrom is not null || query.DeadLetteredBefore is not null;
        AddRange(filters, "latest.at", query.DeadLetteredFrom is not null, query.DeadLetteredBefore is not null);
        var latest = timed
            ? $"CROSS JOIN LATERAL (SELECT t.at FROM {_schema}.job_transitions AS t WHERE t.job_id = j.id ORDER BY t.id DESC LIMIT 1) AS latest"
            : string.Empty;
        return $"""
            SELECT j.id
            FROM {_schema}.jobs AS j
            {latest}
            WHERE {string.Join("\n    AND ", filters)}
            ORDER BY j.id
            LIMIT @size
            """;
    }

    private static void AddNames(List<string> filters, int nameCount)
    {
        if (nameCount == 1)
        {
            filters.Add("j.name = @name");
        }
        else if (nameCount > 1)
        {
            filters.Add("j.name = ANY(@names)");
        }
    }

    private static void AddRange(List<string> filters, string column, bool from, bool before)
    {
        if (from)
        {
            filters.Add($"{column} >= @from");
        }

        if (before)
        {
            filters.Add($"{column} < @before");
        }
    }

    /// <summary>
    /// The job columns in the order <see cref="PostgreSqlJobStore"/> reads them, <see cref="JobColumnCount"/> of them;
    /// parameters as JSON text. The occurrence id is there for the statements that record an occurrence's outcome.
    /// </summary>
    private static string JobColumns(string alias) =>
        $"{alias}.id, {alias}.name, {alias}.queue, {alias}.priority, {alias}.state, {alias}.payload, {alias}.created_at, " +
        $"{alias}.scheduled_at, {alias}.retry_at, {alias}.attempt, {alias}.max_attempts, {alias}.retry_delay_ticks, " +
        $"{alias}.timeout_ticks, {alias}.lease_owner, {alias}.lease_expires_at, {alias}.parent_id, {alias}.trace_parent, " +
        $"{alias}.trace_state, {alias}.parameters::text AS parameters, {alias}.cancel_requested, {alias}.lease_token, " +
        $"{alias}.unique_key, {alias}.occurrence_id, {alias}.continuation_condition, {alias}.concurrency_key, " +
        $"{alias}.rate_limit_key, {alias}.long_running, {alias}.batch_id, {alias}.tags, {alias}.correlation_id, " +
        $"{alias}.progress, {alias}.progress_message, {alias}.progress_attempt, {alias}.progress_at";

    /// <summary>The batch columns in the order <see cref="PostgreSqlJobStore"/> reads them, <see cref="BatchColumnCount"/> of them.</summary>
    private static string BatchColumns(string alias) =>
        $"{alias}.id, {alias}.name, {alias}.state, {alias}.member_count, {alias}.created_at";

    /// <summary>
    /// The columns of a job's summary in the order <see cref="PostgreSqlJobStore"/> reads them: no payload or parameters,
    /// whose size has no bound. The progress columns close the list, in <see cref="JobColumns"/>'s order.
    /// </summary>
    private static string SummaryColumns(string alias) =>
        $"{alias}.id, {alias}.name, {alias}.queue, {alias}.priority, {alias}.state, {alias}.created_at, " +
        $"{alias}.scheduled_at, {alias}.retry_at, {alias}.attempt, {alias}.max_attempts, {alias}.parent_id, " +
        $"{alias}.progress, {alias}.progress_message, {alias}.progress_attempt, {alias}.progress_at";

    /// <summary>
    /// The store id an index entry's job id text names, or null when it names none: the entries take any id, and a cast
    /// of one that is not 19 digits within bigint's range would fail the statement.
    /// </summary>
    private static string StoreIdOf(string jobId) =>
        $"CASE WHEN length({jobId}) = 19 AND {jobId} ~ '^[0-9]+$' AND {jobId} COLLATE \"C\" <= '9223372036854775807' THEN {jobId}::bigint END";

    /// <summary>
    /// A text that orders as <paramref name="text"/> does ordinally, by UTF-16 code units, in the "C" collation, which
    /// orders by UTF-8 bytes: those put U+E000 to U+FFFF (lead bytes EE and EF) before the supplementary characters
    /// (F0 to F4), and UTF-16 after them. The bytes are read as one character each and the two lead bytes moved past F4,
    /// where no other UTF-8 byte lies.
    /// </summary>
    private static string OrdinalKey(string text) =>
        $"translate(convert_from(convert_to({text}, 'UTF8'), 'LATIN1'), chr(238) || chr(239), chr(245) || chr(246)) COLLATE \"C\"";

    /// <summary>An enum value as the number a statement's text names it by.</summary>
    public static string Number<T>(T value)
        where T : struct, Enum => Convert.ToInt32(value, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture);
}
