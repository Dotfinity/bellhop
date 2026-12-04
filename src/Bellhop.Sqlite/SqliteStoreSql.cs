using System.Globalization;
using Bellhop.Jobs;
using Bellhop.Scheduling;
using Bellhop.Storage;
using Bellhop.Throttling;

namespace Bellhop.Sqlite;

/// <summary>
/// The statements the SQLite store runs, written once for its table prefix. Each runs on its own, or inside the
/// transaction its caller opens: a write in the write transaction every write takes, so what a statement reads before
/// it writes cannot change in between, and a write that reads, decides and writes in several statements is as atomic as
/// one statement.
/// </summary>
/// <remarks>
/// <para>
/// States and reasons are written into the text as numbers, not passed as parameters: SQLite uses a partial index only
/// when the query's WHERE repeats the index's own terms, literal values included.
/// </para>
/// <para>
/// The namespace is the parameter <c>@namespace</c>, which the store gives every command, so one text serves every
/// namespace. Times are parameters in UTC ticks from the store's clock, <c>@now</c> for the call's time; no statement
/// reads SQLite's own time. Lists go in as one JSON array parameter, read with <c>json_each</c>. Queues, the maintenance
/// pause and throttles are the whole store's, as in the PostgreSQL store.
/// </para>
/// </remarks>
internal sealed class SqliteStoreSql
{
    /// <summary>The counter that orders jobs as they enter Enqueued.</summary>
    public const string EnqueueOrderCounter = "enqueue_order";

    /// <summary>The counter job leases and the notification lease draw their tokens from.</summary>
    public const string LeaseTokensCounter = "lease_tokens";

    /// <summary>The counter recurring jobs draw their versions from.</summary>
    public const string RecurringVersionsCounter = "recurring_versions";

    /// <summary>How many columns a job is read from: see <see cref="JobColumns"/>.</summary>
    public const int JobColumnCount = 34;

    /// <summary>How many columns a batch is read from, ahead of anything else in the row: see <see cref="BatchColumns"/>.</summary>
    public const int BatchColumnCount = 5;

    /// <summary>
    /// The most names <see cref="QueryJobs"/> walks one by one, each an arm of a compound SELECT: SQLite takes at most 500
    /// arms by default (SQLITE_MAX_COMPOUND_SELECT). More names filter whichever other criterion drives the walk.
    /// </summary>
    public const int MaxNameWalks = 500;

    /// <summary>Whether a table exists, by its name as SQLite's catalog keeps it (unquoted): one row, 0 or 1.</summary>
    public const string TableExists = "SELECT EXISTS (SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = @name)";

    /// <summary>Turns on write-ahead logging, so reads run beside a write. It cannot run inside a transaction.</summary>
    public const string WriteAheadLogging = "PRAGMA journal_mode = WAL";

    /// <summary>Begins a write transaction, waiting for SQLite's write lock.</summary>
    public const string BeginImmediate = "BEGIN IMMEDIATE";

    public const string Commit = "COMMIT";

    /// <summary>
    /// The term the dashboard's indexes of jobs are partial on, true of every job: SQLite uses a partial index only for a
    /// statement that names its terms, so only the dashboard's statements, which name this one, are planned with them.
    /// </summary>
    private const string DashboardTerm = "namespace <> ''";

    public SqliteStoreSql(string prefix)
    {
        StoreStateTableName = $"{prefix}_store_state";
        RecurringJobsTableName = $"{prefix}_recurring_jobs";

        StoreState = TablePrefix.Quote(prefix, "store_state");
        Counters = TablePrefix.Quote(prefix, "counters");
        Jobs = TablePrefix.Quote(prefix, "jobs");
        JobTransitions = TablePrefix.Quote(prefix, "job_transitions");
        JobIndex = TablePrefix.Quote(prefix, "job_index");
        JobLogLines = TablePrefix.Quote(prefix, "job_log_lines");
        Batches = TablePrefix.Quote(prefix, "batches");
        Queues = TablePrefix.Quote(prefix, "queues");
        Throttles = TablePrefix.Quote(prefix, "throttles");
        ThrottleStarts = TablePrefix.Quote(prefix, "throttle_starts");
        Nodes = TablePrefix.Quote(prefix, "nodes");
        RecurringJobs = TablePrefix.Quote(prefix, "recurring_jobs");
        RecurringOccurrences = TablePrefix.Quote(prefix, "recurring_occurrences");
        RecurringOutcomes = TablePrefix.Quote(prefix, "recurring_outcomes");
        RecurringMisses = TablePrefix.Quote(prefix, "recurring_misses");
        NotificationLease = TablePrefix.Quote(prefix, "notification_lease");
        NotificationRuleSet = TablePrefix.Quote(prefix, "notification_rule_set");
        NotificationRules = TablePrefix.Quote(prefix, "notification_rules");
        NotificationDeliveries = TablePrefix.Quote(prefix, "notification_deliveries");
        NotificationRuleCooldowns = TablePrefix.Quote(prefix, "notification_rule_cooldowns");
        NotificationRuleVersions = TablePrefix.Quote(prefix, "notification_rule_versions");
        NotificationEventMarks = TablePrefix.Quote(prefix, "notification_event_marks");
        NotificationRateProgress = TablePrefix.Quote(prefix, "notification_rate_progress");
        NotificationRateTotals = TablePrefix.Quote(prefix, "notification_rate_totals");
        NotificationRateCounts = TablePrefix.Quote(prefix, "notification_rate_counts");
        ApiKeys = TablePrefix.Quote(prefix, "api_keys");
        NodeSamples = TablePrefix.Quote(prefix, "node_samples");
        Launches = TablePrefix.Quote(prefix, "launches");

        var jobs = Jobs;
        var scheduled = Number(JobState.Scheduled);
        var enqueued = Number(JobState.Enqueued);
        var processing = Number(JobState.Processing);
        var succeeded = Number(JobState.Succeeded);
        var failed = Number(JobState.Failed);
        var deadLettered = Number(JobState.DeadLettered);
        var cancelled = Number(JobState.Cancelled);
        var awaiting = Number(JobState.Awaiting);
        var unroutable = Number(JobState.Unroutable);
        var finished = string.Join(", ", succeeded, deadLettered, cancelled);

        // The terms of the partial unique index over the active jobs' keys, written as the index writes them.
        var active = string.Join(", ", scheduled, enqueued, processing, failed, awaiting, unroutable);
        var batchConditions = string.Join(", ", Number(ContinuationCondition.OnBatchSucceeded), Number(ContinuationCondition.OnBatchCompleted));
        var onSuccess = Number(ContinuationCondition.OnSuccess);
        var onFailure = Number(ContinuationCondition.OnFailure);
        var batchOpen = Number(BatchState.Open);
        var batchSucceeded = Number(BatchState.Succeeded);
        var batchCompleted = Number(BatchState.Completed);

        StoredVersion = $"SELECT schema_version FROM {StoreState}";
        NextCounter = $"UPDATE {Counters} SET value = value + @count WHERE name = @counter RETURNING value";

        GetJob = $"SELECT {JobColumns("j.")} FROM {jobs} AS j WHERE j.id = @id AND j.namespace = @namespace";

        // A job of the namespace that may be held by an attempt: present, Processing and under the given lease.
        const string Held = "id = @id AND namespace = @namespace AND state = 2 AND lease_token = @lease_token";

        // The unique index decides a key: a row it refuses is not inserted, and no row comes back. The conflict target
        // names that index alone, so any other conflict, such as one of ids, still fails the statement.
        var keyHeld = $"ON CONFLICT (namespace, unique_key) WHERE unique_key IS NOT NULL AND state IN ({active}) DO NOTHING";
        InsertJob = $"""
            INSERT INTO {jobs} (namespace, name, queue, priority, state, payload, created_at, scheduled_at, enqueued_at,
                enqueue_order, max_attempts, retry_delay_ticks, timeout_ticks, parent_id, trace_parent, trace_state, unique_key,
                occurrence_id, continuation_condition, concurrency_key, rate_limit_key, long_running, batch_id, tags,
                correlation_id, parameters)
            VALUES (@namespace, @name, @queue, @priority, @state, @payload, @now, @scheduled_at,
                CASE WHEN @state = {enqueued} THEN @now END, CASE WHEN @state = {enqueued} THEN @enqueue_order END,
                @max_attempts, @retry_delay_ticks, @timeout_ticks, @parent_id, @trace_parent, @trace_state, @unique_key,
                @occurrence_id, @condition, @concurrency_key, @rate_limit_key, @long_running, @batch_id, @tags,
                coalesce((SELECT c.correlation_id FROM {jobs} AS c WHERE c.id = @continues AND c.namespace = @namespace),
                    @correlation_id),
                @parameters)
            {keyHeld}
            RETURNING id
            """;

        // Files the jobs @ids names in the secondary index: under the tag index once for each of their tags, and under
        // the correlation-id index when they have an id. The index names are constants of the code.
        var indexJobs = $"""
            INSERT OR IGNORE INTO {JobIndex} (index_name, value, job_id, namespace)
            SELECT '{IJobIndex.TagIndex}', t.value, printf('%019d', j.id), j.namespace
            FROM {jobs} AS j, json_each(j.tags) AS t
            WHERE j.id IN (SELECT value FROM json_each(@ids))
            UNION ALL
            SELECT '{IJobIndex.CorrelationIdIndex}', j.correlation_id, printf('%019d', j.id), j.namespace
            FROM {jobs} AS j
            WHERE j.id IN (SELECT value FROM json_each(@ids)) AND j.correlation_id IS NOT NULL
            """;

        // The Created transitions of the jobs @ids names, each in the state it was stored in; then their index entries.
        RecordCreated = $"""
            INSERT INTO {JobTransitions} (job_id, from_state, to_state, at, node, reason)
            SELECT j.id, NULL, j.state, @now, @node, @reason FROM {jobs} AS j WHERE j.id IN (SELECT value FROM json_each(@ids));
            {indexJobs}
            """;

        InsertTransition = $"""
            INSERT INTO {JobTransitions} (job_id, from_state, to_state, at, node, reason, exception_type, message, stack_trace,
                lease_token, attempt)
            VALUES (@job_id, @from_state, @to_state, @now, @node, @reason, @exception_type, @message, @stack_trace,
                @transition_lease_token, @transition_attempt)
            """;

        // The active job holding a key, written as the unique index's terms so the index serves it.
        FindHolder = $"""
            SELECT id, state FROM {jobs}
            WHERE namespace = @namespace AND unique_key = @unique_key AND unique_key IS NOT NULL AND state IN ({active})
            LIMIT 1
            """;

        FindHolders = $"""
            SELECT unique_key, id FROM {jobs}
            WHERE namespace = @namespace AND unique_key IN (SELECT value FROM json_each(@keys)) AND unique_key IS NOT NULL
                AND state IN ({active})
            """;

        Reschedule = $"UPDATE {jobs} SET scheduled_at = @scheduled_at WHERE id = @id AND state = {scheduled}";

        // One statement stores every job of a bulk call, from one JSON array: each element is a job, in the call's
        // order, with its enqueue order drawn by the caller, which maps the ids back to the jobs. The unique index
        // decides each key, as for one job: a job it refuses is not inserted, and no row comes back for it. The WHERE
        // keeps SQLite's parser from reading the ON CONFLICT as a join's ON.
        InsertJobs = $"""
            INSERT INTO {jobs} (namespace, name, queue, priority, state, payload, created_at, enqueued_at, enqueue_order,
                max_attempts, retry_delay_ticks, timeout_ticks, parent_id, trace_parent, trace_state, unique_key,
                concurrency_key, rate_limit_key, long_running, tags, correlation_id, parameters)
            SELECT @namespace, json_extract(i.value, '$.name'), json_extract(i.value, '$.queue'),
                json_extract(i.value, '$.priority'), {enqueued}, json_extract(i.value, '$.payload'), @now, @now,
                json_extract(i.value, '$.order'), json_extract(i.value, '$.maxAttempts'), json_extract(i.value, '$.retry'),
                json_extract(i.value, '$.timeout'), json_extract(i.value, '$.parentId'), json_extract(i.value, '$.traceParent'),
                json_extract(i.value, '$.traceState'), json_extract(i.value, '$.uniqueKey'),
                json_extract(i.value, '$.concurrencyKey'), json_extract(i.value, '$.rateLimitKey'),
                json_extract(i.value, '$.longRunning'), json_extract(i.value, '$.tags'),
                json_extract(i.value, '$.correlationId'), json_extract(i.value, '$.parameters')
            FROM json_each(@jobs) AS i
            WHERE true
            ORDER BY i.key
            {keyHeld}
            RETURNING id, enqueue_order
            """;

        // The due jobs, each kind through its own partial index, earliest first.
        GetDueJobs = $"""
            SELECT id, state, due_at FROM (
                SELECT id, state, scheduled_at AS due_at FROM {jobs}
                WHERE state = {scheduled} AND scheduled_at <= @now AND namespace = @namespace
                ORDER BY scheduled_at, id LIMIT @max_count)
            UNION ALL
            SELECT id, state, due_at FROM (
                SELECT id, state, retry_at AS due_at FROM {jobs}
                WHERE state = {failed} AND retry_at <= @now AND namespace = @namespace
                ORDER BY retry_at, id LIMIT @max_count)
            ORDER BY due_at, id
            LIMIT @max_count
            """;

        // The earliest later due time of each kind, each one seek of its partial index, bounded by the look-ahead's end
        // as the index does not lead with the namespace.
        GetNextDueTimes = $"""
            SELECT
                (SELECT scheduled_at FROM {jobs}
                    WHERE state = {scheduled} AND scheduled_at > @now AND scheduled_at <= @until AND namespace = @namespace
                    ORDER BY scheduled_at LIMIT 1),
                (SELECT retry_at FROM {jobs}
                    WHERE state = {failed} AND retry_at > @now AND retry_at <= @until AND namespace = @namespace
                    ORDER BY retry_at LIMIT 1)
            """;

        // Moves a job from the state it was read in; one entering Enqueued takes the enqueue order drawn for it.
        MoveJob = $"""
            UPDATE {jobs}
            SET state = @to_state,
                retry_at = CASE WHEN @to_state = {enqueued} THEN NULL ELSE retry_at END,
                enqueued_at = CASE WHEN @to_state = {enqueued} THEN @now ELSE enqueued_at END,
                enqueue_order = CASE WHEN @to_state = {enqueued} THEN @enqueue_order ELSE enqueue_order END
            WHERE id = @id AND state = @from_state
            RETURNING {JobColumns(string.Empty)}
            """;

        // One cheap indexed read: whether any job of the claim's names waits in one of its queues that admits claims.
        HasClaimableJob = $"""
            SELECT EXISTS (
                SELECT 1 FROM {jobs} AS j
                WHERE j.state = {enqueued} AND j.queue IN (SELECT value FROM json_each(@queues)) AND j.namespace = @namespace
                    AND j.name IN (SELECT value FROM json_each(@names))
                    AND NOT EXISTS (SELECT 1 FROM {Queues} AS c WHERE c.name = j.queue AND c.is_paused = 1)
            ) AND (SELECT maintenance_on FROM {StoreState}) = 0
            """;

        // The queues are judged once each: a paused queue, or one with as many jobs processing as its limit, admits no
        // claim. The throttles are judged once per claim: the concurrency keys with as many jobs processing as their
        // Max, the rate-limit keys with as many starts in their window as their limit, and the node's processing
        // LongRunning jobs. A queue's limit and a key's Max count the processing jobs of every namespace.
        var admitted = $"""
            admitted AS (
                SELECT q.value AS name, q.key AS position
                FROM json_each(@queues) AS q
                LEFT JOIN {Queues} AS c ON c.name = q.value
                WHERE (SELECT maintenance_on FROM {StoreState}) = 0
                    AND (c.name IS NULL OR (c.is_paused = 0 AND (c.concurrency_limit IS NULL
                        OR (SELECT count(*) FROM {jobs} AS p WHERE p.state = {processing} AND p.queue = q.value) < c.concurrency_limit)))
            )
            """;

        // Each admitted queue's first waiting job is found by one ordered seek, and the first queue in the claim's order
        // that has one wins: no index gives an order led by the queue's position, so a single ORDER BY would read and
        // sort the whole backlog. MATERIALIZED runs each seek once; inlined, SQLite runs it in both the WHERE and the
        // result.
        ClaimCandidate = $"""
            WITH {admitted}, full_keys AS MATERIALIZED (
                SELECT p.concurrency_key AS key
                FROM {jobs} AS p
                LEFT JOIN {Throttles} AS t ON t.key = p.concurrency_key
                WHERE p.state = {processing} AND p.concurrency_key IS NOT NULL
                GROUP BY p.concurrency_key
                HAVING count(*) >= coalesce(max(t.concurrency_key_max), 1)
            ), exhausted_keys AS MATERIALIZED (
                SELECT t.key FROM {Throttles} AS t WHERE {RateExhausted("t")}
            ), picked AS MATERIALIZED (
                SELECT a.position, (
                    SELECT j.id
                    FROM {jobs} AS j
                    WHERE j.queue = a.name AND j.state = {enqueued} AND j.namespace = @namespace
                        AND j.name IN (SELECT value FROM json_each(@names))
                        AND (j.concurrency_key IS NULL OR j.concurrency_key NOT IN (SELECT key FROM full_keys))
                        AND (j.rate_limit_key IS NULL OR j.rate_limit_key NOT IN (SELECT key FROM exhausted_keys))
                        AND (j.long_running = 0 OR @long_running_limit IS NULL
                            OR (SELECT count(*) FROM {jobs} AS p WHERE p.state = {processing} AND p.long_running = 1 AND p.lease_owner = @node)
                                < @long_running_limit)
                    ORDER BY j.priority DESC, j.enqueue_order
                    LIMIT 1) AS id
                FROM admitted AS a
            )
            SELECT id FROM picked
            WHERE id IS NOT NULL
            ORDER BY position
            LIMIT 1
            """;

        // The job is judged as ClaimCandidate judges a candidate; the first refusal that holds is the outcome.
        JudgeClaimById = $"""
            SELECT CASE
                WHEN j.state IS NULL OR j.state <> {enqueued} THEN {Number(JobClaimByIdOutcome.NotEnqueued)}
                WHEN (SELECT maintenance_on FROM {StoreState}) = 1 OR NOT (c.name IS NULL OR (c.is_paused = 0 AND (c.concurrency_limit IS NULL
                    OR (SELECT count(*) FROM {jobs} AS p WHERE p.state = {processing} AND p.queue = j.queue) < c.concurrency_limit)))
                    THEN {Number(JobClaimByIdOutcome.ProcessingControls)}
                WHEN j.concurrency_key IS NOT NULL AND (SELECT count(*) FROM {jobs} AS p
                        WHERE p.state = {processing} AND p.concurrency_key = j.concurrency_key) >= coalesce(k.concurrency_key_max, 1)
                    THEN {Number(JobClaimByIdOutcome.ConcurrencyKeyHeld)}
                WHEN r.key IS NOT NULL AND {RateExhausted("r")} THEN {Number(JobClaimByIdOutcome.RateLimitReached)}
                ELSE {Number(JobClaimByIdOutcome.Claimed)} END
            FROM (SELECT 1) AS one
            LEFT JOIN {jobs} AS j ON j.id = @id AND j.namespace = @namespace
            LEFT JOIN {Queues} AS c ON c.name = j.queue
            LEFT JOIN {Throttles} AS k ON k.key = j.concurrency_key
            LEFT JOIN {Throttles} AS r ON r.key = j.rate_limit_key
            """;

        IsEnqueued = $"SELECT EXISTS (SELECT 1 FROM {jobs} WHERE id = @id AND namespace = @namespace AND state = {enqueued})";

        TakeJob = $"""
            UPDATE {jobs}
            SET state = {processing}, attempt = attempt + 1, lease_owner = @node, lease_token = @lease_token,
                lease_expires_at = @lease_expires_at
            WHERE id = @id AND state = {enqueued}
            RETURNING {JobColumns(string.Empty)}, enqueued_at
            """;

        // A claimed job whose rate-limit key has a rate limit records a start, and the key keeps its latest rate_limit
        // starts.
        RecordStart = $"""
            INSERT INTO {ThrottleStarts} (key, started_at)
            SELECT t.key, @now FROM {Throttles} AS t WHERE t.key = @key AND t.rate_limit IS NOT NULL;
            DELETE FROM {ThrottleStarts}
            WHERE key = @key AND id NOT IN (
                SELECT s.id FROM {ThrottleStarts} AS s WHERE s.key = @key
                ORDER BY s.started_at DESC, s.id DESC
                LIMIT coalesce((SELECT t.rate_limit FROM {Throttles} AS t WHERE t.key = @key), 0))
            """;

        RenewLease = $"""
            UPDATE {jobs} SET lease_expires_at = max(lease_expires_at, @lease_expires_at)
            WHERE {Held}
            RETURNING lease_expires_at
            """;

        // The result is written only with one, so a success without a result leaves the stored one: only a requeue,
        // which clears it, lets a job succeed again.
        string MarkSucceeded(string result) => $"""
            UPDATE {jobs}
            SET state = {succeeded}, parameters = coalesce(@parameters, parameters),
                lease_owner = NULL, lease_token = NULL, lease_expires_at = NULL{result}
            WHERE {Held}
            RETURNING id
            """;
        MarkJobSucceeded = MarkSucceeded(string.Empty);
        MarkJobSucceededWithResult = MarkSucceeded(", result = @result, result_size = @result_size");

        GetJobResult = $"SELECT result, result_size FROM {jobs} WHERE id = @id AND namespace = @namespace";

        MarkJobFailed = $"""
            UPDATE {jobs}
            SET state = CASE WHEN @retry_at IS NULL THEN {deadLettered} ELSE {failed} END, retry_at = @retry_at,
                parameters = coalesce(@parameters, parameters), lease_owner = NULL, lease_token = NULL, lease_expires_at = NULL
            WHERE {Held} AND NOT (cancel_requested = 1 AND (@retry_at IS NOT NULL OR @reason = {Number(JobTransitionReason.Timeout)}))
            RETURNING id, state, attempt
            """;

        MarkJobCancelled = $"""
            UPDATE {jobs}
            SET state = {cancelled}, parameters = coalesce(@parameters, parameters),
                lease_owner = NULL, lease_token = NULL, lease_expires_at = NULL
            WHERE {Held} AND cancel_requested = 1
            RETURNING id
            """;

        // Records the outcome of an occurrence's job that is finished, replacing the name's last one; not while another
        // namespace holds the name, whose outcome a late job of an occurrence created before the name moved must not
        // replace. A job of no occurrence records nothing.
        var outcomeConflict = $"""
            ON CONFLICT (name) DO UPDATE SET kind = excluded.kind, occurrence_id = excluded.occurrence_id,
                scheduled_for = excluded.scheduled_for, job_id = excluded.job_id, skip_reason = excluded.skip_reason,
                at = excluded.at, namespace = excluded.namespace
            WHERE NOT EXISTS (SELECT 1 FROM {RecurringJobs} AS holder
                WHERE holder.name = excluded.name AND holder.namespace <> excluded.namespace)
            """;
        RecordOutcome = $"""
            INSERT INTO {RecurringOutcomes} (name, kind, occurrence_id, scheduled_for, job_id, skip_reason, at, namespace)
            SELECT o.name,
                CASE m.state WHEN {succeeded} THEN {Number(RecurringJobOutcomeKind.Succeeded)}
                    WHEN {deadLettered} THEN {Number(RecurringJobOutcomeKind.DeadLettered)}
                    ELSE {Number(RecurringJobOutcomeKind.Cancelled)} END,
                o.id, o.scheduled_for, m.id, NULL, @now, @namespace
            FROM {jobs} AS m
            JOIN {RecurringOccurrences} AS o ON o.id = m.occurrence_id AND o.namespace = @namespace
            WHERE m.id = @job_id AND m.state IN ({finished})
            {outcomeConflict}
            """;

        RecordSkipOutcome = $"""
            INSERT INTO {RecurringOutcomes} (name, kind, occurrence_id, scheduled_for, job_id, skip_reason, at, namespace)
            VALUES (@name, {Number(RecurringJobOutcomeKind.Skipped)}, @occurrence_id, @scheduled_for, NULL, @skip_reason, @now, @namespace)
            {outcomeConflict}
            """;

        GetJobHistory = $"""
            SELECT t.from_state, t.to_state, t.at, t.node, t.reason, t.exception_type, t.message, t.stack_trace, t.detachment
            FROM {jobs} AS j
            JOIN {JobTransitions} AS t ON t.job_id = j.id
            WHERE j.id = @id AND j.namespace = @namespace
            ORDER BY t.id
            """;

        GetExpiredLeases = $"""
            SELECT id FROM {jobs}
            WHERE state = {processing} AND lease_expires_at < @now AND namespace = @namespace
            ORDER BY lease_expires_at, id
            LIMIT @max_count
            """;

        RecoverLease = $"""
            UPDATE {jobs}
            SET state = CASE WHEN attempt >= max_attempts THEN {deadLettered} WHEN cancel_requested = 1 THEN {cancelled} ELSE {enqueued} END,
                lease_owner = NULL, lease_token = NULL, lease_expires_at = NULL,
                enqueued_at = CASE WHEN attempt < max_attempts AND cancel_requested = 0 THEN @now ELSE enqueued_at END,
                enqueue_order = CASE WHEN attempt < max_attempts AND cancel_requested = 0 THEN @enqueue_order ELSE enqueue_order END
            WHERE id = @id AND state = {processing}
            RETURNING {JobColumns(string.Empty)}
            """;

        ReleaseJob = $"""
            UPDATE {jobs}
            SET state = {enqueued}, attempt = attempt - 1, lease_owner = NULL, lease_token = NULL, lease_expires_at = NULL,
                enqueued_at = @now, enqueue_order = @enqueue_order
            WHERE {Held} AND cancel_requested = 0
            RETURNING id
            """;

        GetJobForChange = $"SELECT {JobColumns("j.")} FROM {jobs} AS j WHERE j.id = @id AND j.namespace = @namespace";

        CancelJob = $"""
            UPDATE {jobs} SET state = {cancelled}, retry_at = NULL WHERE id = @id
            RETURNING {JobColumns(string.Empty)}
            """;

        RequestCancellation = $"""
            UPDATE {jobs} SET cancel_requested = 1 WHERE id = @id
            RETURNING {JobColumns(string.Empty)}
            """;

        GetCancellationRequests = $"""
            SELECT id FROM {jobs}
            WHERE state = {processing} AND lease_owner = @node AND cancel_requested = 1 AND namespace = @namespace
            ORDER BY id
            """;

        RecordDetachment = $"""
            UPDATE {JobTransitions}
            SET detachment = coalesce(detachment, @detachment)
            WHERE job_id = @id AND reason = {Number(JobTransitionReason.Claimed)} AND lease_token = @lease_token
                AND EXISTS (SELECT 1 FROM {jobs} AS j WHERE j.id = @id AND j.namespace = @namespace)
            """;

        FindOtherHolder = $"""
            SELECT id FROM {jobs}
            WHERE namespace = @namespace AND unique_key = @unique_key AND unique_key IS NOT NULL AND state IN ({active}) AND id <> @id
            LIMIT 1
            """;

        RequeueJob = $"""
            UPDATE {jobs}
            SET state = {enqueued}, attempt = 0, cancel_requested = 0, retry_at = NULL, result = NULL, result_size = NULL,
                enqueued_at = @now, enqueue_order = @enqueue_order
            WHERE id = @id
            RETURNING {JobColumns(string.Empty)}
            """;

        // A dead-lettered job's latest transition is the one into DeadLettered.
        var latestAt = LatestAt();
        var deadLetterFilters = $"""
            AND j.state = {deadLettered} AND j.namespace = @namespace
                AND (@names IS NULL OR j.name IN (SELECT value FROM json_each(@names)))
                AND (@queue IS NULL OR j.queue = @queue)
                AND (@from IS NULL OR {latestAt} >= @from)
                AND (@before IS NULL OR {latestAt} < @before)
            """;

        // QueryDeadLetteredJobs for one tag, walked from the tag's index entries in id order, so a rare tag costs a few rows.
        QueryDeadLetteredJobsByTag = $"""
            SELECT j.id
            FROM {JobIndex} AS x
            JOIN {jobs} AS j ON j.id = {StoreIdOf("x.job_id")}
            WHERE x.index_name = '{IJobIndex.TagIndex}' AND x.value = @tag AND x.job_id > coalesce(@after, '')
                {deadLetterFilters}
            ORDER BY x.job_id
            LIMIT @size
            """;

        // History and log lines go with the job by their foreign keys; index entries are removed by the job's id.
        DeleteJob = $"""
            DELETE FROM {jobs} WHERE id = @id;
            DELETE FROM {JobIndex} WHERE job_id = printf('%019d', @id) AND namespace = @namespace
            """;

        GetQueue = $"SELECT is_paused, concurrency_limit FROM {Queues} WHERE name = @name";

        UpsertQueue = $"""
            INSERT INTO {Queues} (name, is_paused, concurrency_limit) VALUES (@name, @is_paused, @concurrency_limit)
            ON CONFLICT (name) DO UPDATE SET is_paused = excluded.is_paused, concurrency_limit = excluded.concurrency_limit
            """;

        DeleteQueue = $"DELETE FROM {Queues} WHERE name = @name";

        SetMaintenance = $"UPDATE {StoreState} SET maintenance_on = @maintenance_on WHERE maintenance_on <> @maintenance_on";

        GetMaintenance = $"SELECT maintenance_on FROM {StoreState}";

        GetQueues = $"SELECT name, is_paused, concurrency_limit FROM {Queues} ORDER BY name";

        RecordHeartbeat = $"""
            INSERT INTO {Nodes} (node, names, recurring_jobs, last_heartbeat_at, namespace)
            VALUES (@node, @names, @recurring_jobs, @now, @namespace)
            ON CONFLICT (node) DO UPDATE
            SET names = excluded.names, recurring_jobs = excluded.recurring_jobs, last_heartbeat_at = excluded.last_heartbeat_at,
                namespace = excluded.namespace, stopped_at = NULL
            """;

        RecordNodeStopped = $"UPDATE {Nodes} SET stopped_at = @now WHERE node = @node";

        GetUnroutableJobs = $"""
            SELECT id FROM {jobs}
            WHERE state = {unroutable} AND name IN (SELECT value FROM json_each(@names)) AND namespace = @namespace
            ORDER BY id
            LIMIT @max_count
            """;

        // Only the namespace's live nodes route its jobs. The write lock keeps heartbeats out until the marking ends.
        GetStaleJobs = $"""
            SELECT w.id FROM {jobs} AS w
            WHERE w.state = {enqueued} AND w.enqueued_at < @stale_before AND w.namespace = @namespace
                AND w.name NOT IN (
                    SELECT n.value FROM {Nodes} AS r, json_each(r.names) AS n
                    WHERE r.last_heartbeat_at > @lost_before AND r.namespace = @namespace)
            ORDER BY w.enqueued_at, w.id
            LIMIT @max_count
            """;

        GetNodes = $"""
            SELECT node, names, recurring_jobs, last_heartbeat_at, namespace, stopped_at
            FROM {Nodes}
            WHERE namespace = @namespace
            ORDER BY node
            """;

        // The overview's latest heartbeat: one backward seek of nodes_by_heartbeat, whose term the statement repeats.
        GetLatestHeartbeat = $"""
            SELECT max(n.last_heartbeat_at) FROM {Nodes} AS n WHERE n.namespace = @namespace AND n.{DashboardTerm}
            """;

        // The dashboard's page of the nodes seen since a time. The samples' nodes are walked by a skip scan of the samples'
        // primary key: each step one seek to the next node past the one before, and a node counts when one probe of the key
        // finds a sample at or after @sample_since. The walk counts the nodes that count and stops once the page is full,
        // as a recursive query runs to its end otherwise; it reads no sample. The nodes with a recent heartbeat come from
        // nodes_by_heartbeat, whose term the statement repeats; the unary + keeps the cursor's term off the primary key,
        // which would read every node past the cursor. BINARY order is byte order over UTF-8, so code point order.
        GetSeenNodePage = $"""
            WITH RECURSIVE walk (node, taken) AS (
                SELECT (SELECT t.node FROM {NodeSamples} AS t
                    WHERE t.namespace = @namespace AND t.node > coalesce(@after, '') ORDER BY t.node LIMIT 1), 0
                WHERE @sample_since IS NOT NULL
                UNION ALL
                SELECT (SELECT t.node FROM {NodeSamples} AS t
                        WHERE t.namespace = @namespace AND t.node > walk.node ORDER BY t.node LIMIT 1),
                    walk.taken + EXISTS (SELECT 1 FROM {NodeSamples} AS u
                        WHERE u.namespace = @namespace AND u.node = walk.node AND u.taken_at >= @sample_since)
                FROM walk
                WHERE walk.node IS NOT NULL AND walk.taken < @max_count
            ), page AS (
                SELECT walk.node AS node FROM walk
                WHERE walk.node IS NOT NULL AND EXISTS (SELECT 1 FROM {NodeSamples} AS u
                    WHERE u.namespace = @namespace AND u.node = walk.node AND u.taken_at >= @sample_since)
                UNION
                SELECT n.node AS node FROM {Nodes} AS n
                WHERE n.namespace = @namespace AND n.{DashboardTerm} AND n.last_heartbeat_at >= @heartbeat_since
                    AND +n.node > coalesce(@after, '')
                ORDER BY node
                LIMIT @max_count
            )
            SELECT page.node, r.names, r.recurring_jobs, r.last_heartbeat_at, r.namespace, r.stopped_at
            FROM page
            LEFT JOIN {Nodes} AS r ON r.node = page.node AND r.namespace = @namespace
            ORDER BY page.node
            """;

        GetSchedulingLag = $"""
            SELECT min(j.enqueued_at)
            FROM {jobs} AS j
            WHERE j.state = {enqueued} AND j.namespace = @namespace
                AND (SELECT maintenance_on FROM {StoreState}) = 0
                AND NOT EXISTS (SELECT 1 FROM {Queues} AS c WHERE c.name = j.queue AND c.is_paused = 1)
            """;

        GetQueueDepths = $"SELECT j.queue, count(*) FROM {jobs} AS j WHERE j.state = {enqueued} AND j.namespace = @namespace GROUP BY j.queue";

        // The first queue past the one given that holds an enqueued job of any namespace: one entry of jobs_enqueued, the
        // first of the next queue, so the walk never reads a queue's backlog.
        string NextEnqueuedQueue(string previous) => $"""
            SELECT e.queue FROM {jobs} AS e
            WHERE e.state = {enqueued} AND e.queue > {previous}
            ORDER BY e.queue
            LIMIT 1
            """;

        // Whether the namespace has an enqueued job in the queue: one probe of jobs_enqueued.
        string HasEnqueued(string queue) =>
            $"EXISTS (SELECT 1 FROM {jobs} AS m WHERE m.state = {enqueued} AND m.queue = {queue} AND m.namespace = @namespace)";

        // The dashboard's page of queues. The walk steps from queue to queue that holds an enqueued job of any namespace,
        // one seek each, counting the namespace's queues before each (one probe each), and stops one step past the
        // @max_count-th, so it reads the queues up to the page's last and none of their backlogs. SQLite has no lateral
        // join, so a row's count covers the queues before it, and the page probes each walked queue once more. The
        // queues with a setting come from the queues table's key. The page's depths are counted through jobs_enqueued,
        // each over that queue's enqueued jobs of the namespace alone. BINARY order is byte order over UTF-8, so code
        // point order.
        GetQueuePage = $"""
            WITH RECURSIVE walk (queue, taken) AS (
                SELECT ({NextEnqueuedQueue("coalesce(@after, '')")}), 0
                UNION ALL
                SELECT ({NextEnqueuedQueue("walk.queue")}), walk.taken + {HasEnqueued("walk.queue")}
                FROM walk
                WHERE walk.queue IS NOT NULL AND walk.taken < @max_count
            ), page AS (
                SELECT walk.queue AS queue FROM walk WHERE walk.queue IS NOT NULL AND {HasEnqueued("walk.queue")}
                UNION
                SELECT settings.name FROM (
                    SELECT c.name AS name FROM {Queues} AS c WHERE c.name > coalesce(@after, '') ORDER BY c.name LIMIT @max_count
                ) AS settings
                ORDER BY 1
                LIMIT @max_count
            )
            SELECT page.queue,
                (SELECT count(*) FROM {jobs} AS d WHERE d.state = {enqueued} AND d.queue = page.queue AND d.namespace = @namespace),
                coalesce(c.is_paused, 0), c.concurrency_limit
            FROM page
            LEFT JOIN {Queues} AS c ON c.name = page.queue
            ORDER BY page.queue
            """;

        // The overview's counts read indexes, never a table. The window's successes and failed attempts are range seeks of
        // job_transitions_finished and job_transitions_failed_at, each with a probe of its job's namespace, as transitions
        // carry none; each repeats its index's WHERE term, and its namespace is a filter (+) that SQLite, which plans
        // without statistics, cannot start from, as it did by reading every job of the namespace. The counts by state read
        // jobs_by_state alone, one entry per stored job of the namespace.
        var failedAttemptReasons = string.Join(", ", JobCounts.FailedAttemptReasons.Order().Select(static reason => Number(reason)));
        GetRecentCounts = $"""
            SELECT
                (SELECT count(*) FROM {JobTransitions} AS t JOIN {jobs} AS j ON j.id = t.job_id AND +j.namespace = @namespace
                    WHERE t.to_state IN ({finished}) AND t.to_state = {succeeded} AND t.at > @from AND t.at <= @now),
                (SELECT count(*) FROM {JobTransitions} AS t JOIN {jobs} AS j ON j.id = t.job_id AND +j.namespace = @namespace
                    WHERE t.reason IN ({failedAttemptReasons}) AND t.at > @from AND t.at <= @now)
            """;

        GetStateCounts = $"SELECT j.state, count(*) FROM {jobs} AS j WHERE j.namespace = @namespace AND j.{DashboardTerm} GROUP BY j.state";

        var queryFilters = """
            AND (@state IS NULL OR j.state = @state)
                AND (@names IS NULL OR j.name IN (SELECT value FROM json_each(@names)))
                AND (@queue IS NULL OR j.queue = @queue)
                AND (@parent_id IS NULL OR j.parent_id = @parent_id)
                AND (@from IS NULL OR j.created_at >= @from)
                AND (@before IS NULL OR j.created_at < @before)
            """;

        // Filtered by a tag or a correlation id, walked from that value's index entries in descending id order; every
        // job id sorts before '~'. @also_index and @also_value, when given, a second value the job must be filed under.
        QueryJobsByIndex = $"""
            SELECT {SummaryColumns("j.")}
            FROM {JobIndex} AS x
            JOIN {jobs} AS j ON j.id = {StoreIdOf("x.job_id")}
            WHERE x.index_name = @index_name AND x.value = @value AND x.job_id < coalesce(@after, '~')
                AND (@also_value IS NULL OR EXISTS (
                    SELECT 1 FROM {JobIndex} AS y
                    WHERE y.index_name = @also_index AND y.value = @also_value AND y.job_id = x.job_id))
                AND j.namespace = @namespace
                {queryFilters}
            ORDER BY x.job_id DESC
            LIMIT @size
            """;

        const string RecurringColumns =
            "name, origin, state, state_before_orphan, job_name, schedule, time_mode, time_zone, misfire_policy, " +
            "overlap_policy, orphan_policy, allow_runtime_override, payload, definition_hash, next_run_at, " +
            "max_queued_occurrences, max_run_all_occurrences, active_from, active_until, version";
        const string RecurringValues =
            "@name, @origin, @state, @state_before_orphan, @job_name, @schedule, @time_mode, @time_zone, @misfire_policy, " +
            "@overlap_policy, @orphan_policy, @allow_runtime_override, @payload, @definition_hash, @next_run_at, " +
            "@max_queued_occurrences, @max_run_all_occurrences, @active_from, @active_until, @version";

        GetRecurringJobs = $"SELECT {RecurringColumns} FROM {RecurringJobs} WHERE namespace = @namespace ORDER BY name";

        // Names are unique across the store, so a name another namespace holds is not added either.
        AddRecurringJob = $"""
            INSERT INTO {RecurringJobs} ({RecurringColumns}, namespace) VALUES ({RecurringValues}, @namespace)
            ON CONFLICT (name) DO NOTHING
            """;

        RecurringJobNamespace = $"SELECT namespace FROM {RecurringJobs} WHERE name = @name";

        // A trigger lands only while maintenance is off and the NextRunAt it read has come by the store's clock.
        ReplaceRecurringJob = $"""
            UPDATE {RecurringJobs}
            SET ({RecurringColumns}) = ({RecurringValues})
            WHERE name = @name AND namespace = @namespace AND version = @read_version
                AND (@lands_before IS NULL OR @now < @lands_before)
                AND (@is_trigger = 0 OR ((SELECT maintenance_on FROM {StoreState}) = 0 AND @read_next_run_at <= @now))
            RETURNING version
            """;

        RemoveRecurringJob = $"""
            DELETE FROM {RecurringJobs}
            WHERE name = @name AND namespace = @namespace AND version = @read_version
                AND (@lands_before IS NULL OR @now < @lands_before)
            """;

        // One indexed range read of the active recurring jobs' NextRunAt.
        GetDueRecurringJobs = $"""
            SELECT {RecurringColumns} FROM {RecurringJobs}
            WHERE state = {Number(RecurringJobState.Active)} AND next_run_at <= @now AND namespace = @namespace
            ORDER BY next_run_at, name
            LIMIT @max_count
            """;

        // One probe of the primary key.
        GetRecurringJob = $"SELECT {RecurringColumns} FROM {RecurringJobs} WHERE name = @name AND namespace = @namespace";

        // The dashboard's page of recurring jobs, through recurring_jobs_by_namespace from the cursor; the statement repeats
        // the index's term. BINARY order is code point order.
        GetRecurringJobPage = $"""
            SELECT {RecurringColumns} FROM {RecurringJobs}
            WHERE namespace = @namespace AND namespace <> '' AND name > coalesce(@after, '')
            ORDER BY name
            LIMIT @max_count
            """;

        // The occurrences of a name that a new one can find in the way or supersede: the waiting ones, and the started
        // ones whose job is stored and active (Unroutable included).
        GetOpenOccurrences = $"""
            SELECT o.id, o.state, j.id, j.state
            FROM {RecurringOccurrences} AS o
            JOIN {jobs} AS j ON j.occurrence_id = o.id AND j.state IN ({active}) AND j.namespace = @namespace
            WHERE o.name = @name AND o.namespace = @namespace
            UNION ALL
            SELECT o.id, o.state, NULL, NULL
            FROM {RecurringOccurrences} AS o
            WHERE o.name = @name AND o.namespace = @namespace AND o.state = {Number(RecurringOccurrenceState.Waiting)}
            ORDER BY 1
            """;

        InsertOccurrence = $"""
            INSERT INTO {RecurringOccurrences} (name, state, skip_reason, scheduled_for, job_name, payload, queue, priority,
                max_attempts, retry_delay_ticks, timeout_ticks, parent_id, trace_parent, trace_state, concurrency_key,
                rate_limit_key, long_running, tags, correlation_id, parameters, namespace)
            VALUES (@name, @state, @skip_reason, @scheduled_for, @job_name, @payload, @queue, @priority, @max_attempts,
                @retry_delay_ticks, @timeout_ticks, @parent_id, @trace_parent, @trace_state, @concurrency_key, @rate_limit_key,
                @long_running, @tags, @correlation_id, @parameters, @namespace)
            RETURNING id
            """;

        GetWaitingOccurrenceJob = $"""
            SELECT scheduled_for, job_name, payload, queue, priority, max_attempts, retry_delay_ticks, timeout_ticks,
                parent_id, trace_parent, trace_state, concurrency_key, rate_limit_key, coalesce(long_running, 0),
                coalesce(tags, '[]'), correlation_id, coalesce(parameters, json_object())
            FROM {RecurringOccurrences}
            WHERE id = @occurrence_id AND namespace = @namespace AND state = {Number(RecurringOccurrenceState.Waiting)}
            """;

        // The occurrence started with its job: the job it kept while waiting is no longer needed.
        const string ClearWaitingJob =
            "job_name = NULL, payload = NULL, queue = NULL, priority = NULL, max_attempts = NULL, retry_delay_ticks = NULL, " +
            "timeout_ticks = NULL, parent_id = NULL, trace_parent = NULL, trace_state = NULL, concurrency_key = NULL, " +
            "rate_limit_key = NULL, long_running = NULL, tags = NULL, correlation_id = NULL, parameters = NULL";
        LinkOccurrence = $"""
            UPDATE {RecurringOccurrences}
            SET state = {Number(RecurringOccurrenceState.Started)}, job_id = @job_id, {ClearWaitingJob}
            WHERE id = @occurrence_id AND namespace = @namespace
            """;

        GetWaitingOccurrences = $"""
            SELECT id, scheduled_for FROM {RecurringOccurrences}
            WHERE name = @name AND namespace = @namespace AND state = {Number(RecurringOccurrenceState.Waiting)}
            ORDER BY id
            LIMIT @max_count
            """;

        SkipOccurrences = $"""
            UPDATE {RecurringOccurrences}
            SET state = {Number(RecurringOccurrenceState.Skipped)}, skip_reason = @skip_reason, {ClearWaitingJob}
            WHERE id IN (SELECT value FROM json_each(@ids))
            """;

        GetNamesWithWaitingOccurrences = $"""
            SELECT DISTINCT name FROM {RecurringOccurrences}
            WHERE state = {Number(RecurringOccurrenceState.Waiting)} AND namespace = @namespace
            ORDER BY name
            """;

        RecurringJobExists = $"SELECT EXISTS (SELECT 1 FROM {RecurringJobs} WHERE name = @name AND namespace = @namespace)";

        GetOccurrences = $"""
            SELECT id, state, scheduled_for, job_id, skip_reason
            FROM {RecurringOccurrences}
            WHERE name = @name AND namespace = @namespace
            ORDER BY id
            """;

        // The newest occurrences first, by the (name, id) index, then each one's job and its latest attempt by
        // job_transitions (job_id, id): the latest transition into Processing and the first out of it after that.
        // Materialized, so the start's correlated seek runs once per occurrence.
        GetLatestOccurrences = $"""
            WITH latest AS MATERIALIZED (
                SELECT o.id, o.state, o.scheduled_for, o.job_id, o.skip_reason, j.state AS job_state, (
                    SELECT started.id FROM {JobTransitions} AS started
                    WHERE started.job_id = j.id AND started.to_state = {processing}
                    ORDER BY started.id DESC
                    LIMIT 1) AS started_id
                FROM (
                    SELECT id, state, scheduled_for, job_id, skip_reason
                    FROM {RecurringOccurrences}
                    WHERE name = @name AND namespace = @namespace
                    ORDER BY id DESC
                    LIMIT @max_count
                ) AS o
                LEFT JOIN {jobs} AS j ON j.id = o.job_id AND j.namespace = @namespace
            )
            SELECT latest.id, latest.state, latest.scheduled_for, latest.job_id, latest.skip_reason, latest.job_state, started.at, (
                SELECT ended.at FROM {JobTransitions} AS ended
                WHERE ended.job_id = started.job_id AND ended.id > started.id AND ended.from_state = {processing}
                ORDER BY ended.id
                LIMIT 1)
            FROM latest
            LEFT JOIN {JobTransitions} AS started ON started.id = latest.started_id
            ORDER BY latest.id DESC
            """;

        GetLastOutcome = $"""
            SELECT kind, occurrence_id, scheduled_for, job_id, skip_reason, at
            FROM {RecurringOutcomes}
            WHERE name = @name AND namespace = @namespace
            """;

        // One probe of the primary key per name of the JSON list @names.
        GetLastOutcomes = $"""
            SELECT kind, occurrence_id, scheduled_for, job_id, skip_reason, at, name
            FROM {RecurringOutcomes}
            WHERE name IN (SELECT n.value FROM json_each(@names) AS n) AND namespace = @namespace
            """;

        InsertMiss = $"""
            INSERT INTO {RecurringMisses} (name, first_missed, last_missed, missed_count, dropped_count, dropped_by,
                recorded_at, occurrence_ids, occurrence_states, occurrence_skip_reasons, occurrence_scheduled_for, occurrence_job_ids,
                namespace)
            VALUES (@name, @first_missed, @last_missed, @missed_count, @dropped_count, @dropped_by, @now,
                @occurrence_ids, @occurrence_states, @occurrence_skip_reasons, @occurrence_scheduled_for, @occurrence_job_ids,
                @namespace)
            RETURNING id
            """;

        GetMisses = $"""
            SELECT id, name, first_missed, last_missed, missed_count, dropped_count, dropped_by, recorded_at,
                occurrence_ids, occurrence_states, occurrence_skip_reasons, occurrence_scheduled_for, occurrence_job_ids
            FROM {RecurringMisses}
            WHERE id > @after AND namespace = @namespace
            ORDER BY id
            LIMIT @max_count
            """;

        RemoveExpiredMisses = $"""
            DELETE FROM {RecurringMisses}
            WHERE id IN (
                SELECT id FROM {RecurringMisses}
                WHERE recorded_at < @recorded_before AND namespace = @namespace
                ORDER BY recorded_at, id
                LIMIT @max_count)
            """;

        // The primary key has no namespace: an entry another namespace holds for the same job id is not added again.
        AddIndexEntry = $"""
            INSERT INTO {JobIndex} (index_name, value, job_id, namespace) VALUES (@index_name, @value, @job_id, @namespace)
            ON CONFLICT DO NOTHING
            """;

        RemoveIndexEntry = $"""
            DELETE FROM {JobIndex}
            WHERE index_name = @index_name AND value = @value AND job_id = @job_id AND namespace = @namespace
            """;

        QueryIndex = $"""
            SELECT job_id
            FROM {JobIndex}
            WHERE index_name = @index_name AND value = @value AND (@after IS NULL OR job_id > @after) AND namespace = @namespace
            ORDER BY job_id
            LIMIT @size
            """;

        CountIndex = $"SELECT count(*) FROM {JobIndex} WHERE index_name = @index_name AND value = @value AND namespace = @namespace";

        GetHeldTags = $"SELECT tags FROM {jobs} WHERE {Held}";

        AddJobTag = $"""
            UPDATE {jobs} SET tags = json_insert(tags, '$[#]', @tag) WHERE id = @id;
            INSERT OR IGNORE INTO {JobIndex} (index_name, value, job_id, namespace)
            VALUES ('{IJobIndex.TagIndex}', @tag, printf('%019d', @id), @namespace)
            """;

        GetHeldLog = $"""
            SELECT log_size, log_truncated, (SELECT coalesce(max(l.line_no), 0) FROM {JobLogLines} AS l WHERE l.job_id = @id)
            FROM {jobs}
            WHERE {Held}
            """;

        InsertLogLine = $"""
            INSERT INTO {JobLogLines} (job_id, line_no, attempt, logged_at, level, category, message, property_keys,
                property_values, exception, size)
            VALUES (@id, @line_no, @attempt, @logged_at, @level, @category, @message, @property_keys, @property_values,
                @exception, @size)
            """;

        SetLogSize = $"UPDATE {jobs} SET log_size = @log_size, log_truncated = @log_truncated WHERE id = @id";

        // One row per line in line order, each with the log's mark and size; one row with no line for a job with none,
        // and none for no such job.
        GetJobLog = $"""
            SELECT j.log_truncated, j.log_size, l.attempt, l.logged_at, l.level, l.category, l.message, l.property_keys,
                l.property_values, l.exception
            FROM {jobs} AS j
            LEFT JOIN {JobLogLines} AS l ON l.job_id = j.id
            WHERE j.id = @id AND j.namespace = @namespace
            ORDER BY l.line_no
            """;

        SetJobProgress = $"""
            UPDATE {jobs}
            SET progress = @fraction, progress_message = @message, progress_attempt = attempt, progress_at = @now
            WHERE {Held}
            """;

        // A job has been in its state since its latest transition, or since its creation when it has none.
        string Expired(string alias) => $"""
            {alias}.state IN ({finished})
                AND coalesce(
                    (SELECT t.at FROM {JobTransitions} AS t WHERE t.job_id = {alias}.id ORDER BY t.id DESC LIMIT 1),
                    {alias}.created_at)
                < CASE {alias}.state
                    WHEN {succeeded} THEN @succeeded_before
                    WHEN {cancelled} THEN @cancelled_before
                    ELSE @dead_lettered_before END
            """;

        // One state's expired jobs, oldest finished first: a walk of job_transitions_finished from the state's oldest
        // transition up to its cutoff, keeping each transition that is its job's latest while the job is still in that
        // state, which is when Expired holds. A job with no transition, which no write leaves, is not found. The index's
        // own term comes first, as SQLite uses a partial index only for a query that has it. A member of a batch that is
        // open or completed is kept, so the batch can still complete or succeed; removing the batch takes it. A batch
        // continuation is no member, and a job whose batch is gone is a member of nothing. The limit applies after every
        // filter, so the walk stops at @max_count jobs or at the cutoff, passing over the transitions before it that give
        // no job: other namespaces' (the index has no namespace), earlier ones of jobs that have left the state since, and
        // those of members kept for their batch.
        string ExpiredIn(string state, string before) => $"""
            SELECT * FROM (
                SELECT j.id, t.at
                FROM {JobTransitions} AS t
                JOIN {jobs} AS j ON j.id = t.job_id
                WHERE t.to_state IN ({finished}) AND t.to_state = {state} AND t.at < {before}
                    AND j.state = {state} AND j.namespace = @namespace
                    AND t.id = (SELECT l.id FROM {JobTransitions} AS l WHERE l.job_id = j.id ORDER BY l.id DESC LIMIT 1)
                    AND CASE WHEN j.batch_id IS NULL OR j.continuation_condition IS NOT NULL THEN 1
                        ELSE coalesce((SELECT b.state = {batchSucceeded} FROM {Batches} AS b WHERE b.id = j.batch_id), 1) END
                ORDER BY t.at, t.job_id
                LIMIT @max_count)
            """;

        // The expired jobs, oldest finished first: each state walked on its own, and the oldest of the three walks' jobs.
        GetExpiredJobs = $"""
            SELECT id FROM (
                {ExpiredIn(succeeded, "@succeeded_before")}
                UNION ALL
                {ExpiredIn(cancelled, "@cancelled_before")}
                UNION ALL
                {ExpiredIn(deadLettered, "@dead_lettered_before")})
            ORDER BY at, id
            LIMIT @max_count
            """;

        // History and log lines go with each job by their foreign keys; index entries are removed by the jobs' ids.
        RemoveJobs = $"""
            DELETE FROM {jobs} WHERE id IN (SELECT value FROM json_each(@ids)) RETURNING {JobColumns(string.Empty)}
            """;

        UnindexJobs = $"""
            DELETE FROM {JobIndex}
            WHERE job_id IN (SELECT printf('%019d', value) FROM json_each(@ids)) AND namespace = @namespace
            """;

        // The awaiting continuations the given finished jobs release or cancel, by each one's current state, and below a
        // cancelled one its awaiting continuations, all the way down, with ParentCancelled. Running it again, or for a job
        // that is not finished, finds nothing.
        GetResolutions = $"""
            WITH RECURSIVE parents AS (
                SELECT p.id, p.state FROM {jobs} AS p
                WHERE p.id IN (SELECT value FROM json_each(@ids)) AND p.namespace = @namespace AND p.state IN ({finished})
            ), resolved (id, to_state, reason, depth) AS (
                SELECT c.id,
                    CASE WHEN p.state = {cancelled} OR (p.state = {succeeded} AND c.continuation_condition = {onFailure})
                        THEN {cancelled} ELSE {enqueued} END,
                    CASE WHEN p.state = {cancelled} THEN {Number(JobTransitionReason.ParentCancelled)}
                        WHEN p.state = {deadLettered} THEN {Number(JobTransitionReason.ParentDeadLettered)}
                        WHEN c.continuation_condition = {onFailure} THEN {Number(JobTransitionReason.ConditionNotMet)}
                        ELSE {Number(JobTransitionReason.ParentSucceeded)} END,
                    1
                FROM parents AS p
                JOIN {jobs} AS c ON c.parent_id = printf('%019d', p.id)
                WHERE c.state = {awaiting} AND c.continuation_condition IS NOT NULL AND c.namespace = @namespace
                    AND NOT (p.state = {deadLettered} AND c.continuation_condition = {onSuccess})
                UNION ALL
                SELECT c.id, {cancelled}, {Number(JobTransitionReason.ParentCancelled)}, r.depth + 1
                FROM resolved AS r
                JOIN {jobs} AS c ON c.parent_id = printf('%019d', r.id)
                WHERE r.to_state = {cancelled} AND c.state = {awaiting} AND c.continuation_condition IS NOT NULL
                    AND c.namespace = @namespace
            )
            SELECT id, to_state, reason FROM resolved ORDER BY depth, id
            """;

        // The awaiting continuations of the jobs @parent_ids and the batches @batch_ids names that are no longer
        // stored, run after the write that removed them: a job's with ParentRemoved, a batch's with BatchRemoved, and
        // those below them with ParentCancelled, all the way down. Each row carries the removed job or batch that reached it.
        GetOrphans = $"""
            WITH RECURSIVE roots (id, reason, root_job, root_batch) AS (
                SELECT c.id, {Number(JobTransitionReason.ParentRemoved)}, CAST(c.parent_id AS INTEGER), NULL
                FROM {jobs} AS c
                WHERE c.parent_id IN (
                        SELECT printf('%019d', r.value) FROM json_each(@parent_ids) AS r
                        WHERE NOT EXISTS (SELECT 1 FROM {jobs} AS p WHERE p.id = r.value AND p.namespace = @namespace))
                    AND c.state = {awaiting} AND c.continuation_condition IS NOT NULL AND c.namespace = @namespace
                UNION ALL
                SELECT c.id, {Number(JobTransitionReason.BatchRemoved)}, NULL, c.batch_id
                FROM {jobs} AS c
                WHERE c.batch_id IN (
                        SELECT r.value FROM json_each(@batch_ids) AS r
                        WHERE NOT EXISTS (SELECT 1 FROM {Batches} AS b WHERE b.id = r.value AND b.namespace = @namespace))
                    AND c.state = {awaiting} AND c.continuation_condition IN ({batchConditions}) AND c.namespace = @namespace
            ), cancelled (id, reason, root_job, root_batch, depth) AS (
                SELECT id, reason, root_job, root_batch, 1 FROM roots
                UNION ALL
                SELECT c.id, {Number(JobTransitionReason.ParentCancelled)}, r.root_job, r.root_batch, r.depth + 1
                FROM cancelled AS r
                JOIN {jobs} AS c ON c.parent_id = printf('%019d', r.id)
                WHERE c.state = {awaiting} AND c.continuation_condition IS NOT NULL AND c.namespace = @namespace
            )
            SELECT id, reason, root_job, root_batch FROM cancelled ORDER BY depth, id
            """;

        // The batches of the finished members @ids names that may still move: a succeeded batch is final.
        GetMemberBatches = $"""
            SELECT DISTINCT j.batch_id FROM {jobs} AS j
            JOIN {Batches} AS b ON b.id = j.batch_id AND b.namespace = @namespace AND b.state <> {batchSucceeded}
            WHERE j.id IN (SELECT value FROM json_each(@ids)) AND j.namespace = @namespace AND j.batch_id IS NOT NULL
                AND j.continuation_condition IS NULL AND j.state IN ({finished})
            ORDER BY j.batch_id
            """;

        // Decides a batch by its stored members, as BatchRules.Evaluate does: null while one is unfinished, or when it
        // does not move. A batch with an unfinished member costs one probe of the members' index by state; only a batch
        // none of whose stored members is dead-lettered or cancelled has its succeeded members counted, to tell a
        // deleted member.
        DecideBatch = $"""
            SELECT b.state, CASE
                    WHEN EXISTS (
                        SELECT 1 FROM {jobs} AS m
                        WHERE m.batch_id = b.id AND m.continuation_condition IS NULL AND m.state IN ({active}))
                        THEN NULL
                    WHEN EXISTS (
                        SELECT 1 FROM {jobs} AS m
                        WHERE m.batch_id = b.id AND m.continuation_condition IS NULL AND m.state IN ({deadLettered}, {cancelled}))
                        THEN CASE WHEN b.state = {batchOpen} THEN {batchCompleted} END
                    WHEN (
                        SELECT count(*) FROM {jobs} AS m
                        WHERE m.batch_id = b.id AND m.continuation_condition IS NULL AND m.state = {succeeded}) = b.member_count
                        THEN {batchSucceeded}
                    WHEN b.state = {batchOpen} THEN {batchCompleted}
                END
            FROM {Batches} AS b
            WHERE b.id = @id AND b.namespace = @namespace AND b.state <> {batchSucceeded}
            """;

        MoveBatch = $"UPDATE {Batches} SET state = @state WHERE id = @id RETURNING {BatchColumns(string.Empty)}";

        // The awaiting batch continuations a batch's new state releases, as BatchRules.Release decides.
        GetReleasedContinuations = $"""
            SELECT c.id FROM {jobs} AS c
            WHERE c.batch_id = @id AND c.state = {awaiting} AND c.continuation_condition IN ({batchConditions})
                AND (@state = {batchSucceeded} OR c.continuation_condition = {Number(ContinuationCondition.OnBatchCompleted)})
            ORDER BY c.id
            """;

        GetThrottle = $"SELECT concurrency_key_max, rate_limit, window_ticks, sliding FROM {Throttles} WHERE key = @key";

        UpsertThrottle = $"""
            INSERT INTO {Throttles} (key, concurrency_key_max, rate_limit, window_ticks, sliding)
            VALUES (@key, @concurrency_key_max, @rate_limit, @window_ticks, @sliding)
            ON CONFLICT (key) DO UPDATE SET concurrency_key_max = excluded.concurrency_key_max, rate_limit = excluded.rate_limit,
                window_ticks = excluded.window_ticks, sliding = excluded.sliding
            """;

        DeleteThrottle = $"DELETE FROM {Throttles} WHERE key = @key";

        DeleteThrottleStarts = $"DELETE FROM {ThrottleStarts} WHERE key = @key";

        GetThrottles = $"SELECT key, concurrency_key_max, rate_limit, window_ticks, sliding FROM {Throttles}";

        // Stored open with no member yet: its members, written next in the same transaction, carry its id.
        InsertBatch = $"""
            INSERT INTO {Batches} (name, state, member_count, created_at, namespace)
            VALUES (@name, {batchOpen}, 0, @now, @namespace)
            RETURNING id
            """;

        SetBatchMembers = $"UPDATE {Batches} SET state = @state, member_count = @member_count WHERE id = @id AND namespace = @namespace";

        GetBatch = $"SELECT {BatchColumns("b.")} FROM {Batches} AS b WHERE b.id = @id AND b.namespace = @namespace";

        // The batches retention removes next: no longer open, every stored member finished for longer than its state's
        // retention; of those, lowest id first, whole batches while their members stay within @max_count, the first
        // however many it has. The candidates are a walk of batches_finished, which holds only the batches no longer
        // open, in id order; named, since SQLite, which plans without statistics, chose to read the whole table.
        GetRemovableBatches = $"""
            WITH candidate AS (
                SELECT b.id
                FROM {Batches} AS b INDEXED BY {TablePrefix.Quote(prefix, "batches_finished")}
                WHERE b.state <> {batchOpen} AND b.namespace = @namespace
                    AND NOT EXISTS (
                        SELECT 1 FROM {jobs} AS m
                        WHERE m.batch_id = b.id AND m.continuation_condition IS NULL AND NOT ({Expired("m")}))
                ORDER BY b.id
                LIMIT @max_count
            ), counted AS (
                SELECT c.id,
                    (SELECT count(*) FROM {jobs} AS m WHERE m.batch_id = c.id AND m.continuation_condition IS NULL) AS stored
                FROM candidate AS c
            )
            SELECT id FROM (
                SELECT id, row_number() OVER (ORDER BY id) AS position, sum(stored) OVER (ORDER BY id) AS running
                FROM counted)
            WHERE position = 1 OR running <= @max_count
            ORDER BY id
            """;

        RemoveBatch = $"DELETE FROM {Batches} WHERE id = @id RETURNING {BatchColumns(string.Empty)}";

        RemoveMembers = $"""
            DELETE FROM {jobs} WHERE batch_id = @id AND continuation_condition IS NULL RETURNING {JobColumns(string.Empty)}
            """;

        var keyActive = Number(ApiKeyState.Active);

        // The primary key (namespace, name) and the unique (namespace, key_hash) decide together: a key whose name or
        // hash is held is not inserted, and the statement changes no row. A NOT NULL failure still fails it.
        InsertApiKey = $"""
            INSERT INTO {ApiKeys} (namespace, name, scope, key_hash, created_by, dashboard, created_at, expires_at, state)
            VALUES (@namespace, @name, @scope, @key_hash, @created_by, @dashboard, @created_at, @expires_at, {keyActive})
            ON CONFLICT DO NOTHING
            """;

        const string ApiKeyColumns = "name, scope, key_hash, created_by, created_at, expires_at, state, dashboard";
        FindApiKey = $"SELECT {ApiKeyColumns} FROM {ApiKeys} WHERE namespace = @namespace AND key_hash = @key_hash";

        // BINARY order is byte order over UTF-8, which is ordinal order for the ASCII names keys have.
        GetApiKeys = $"SELECT {ApiKeyColumns} FROM {ApiKeys} WHERE namespace = @namespace ORDER BY name";

        // Through api_keys_by_dashboard from the cursor, so no other dashboard's key is read. The index's partial term is
        // repeated, as SQLite uses a partial index only for a query that names its terms.
        GetApiKeyPage = $"""
            SELECT {ApiKeyColumns} FROM {ApiKeys}
            WHERE namespace = @namespace AND namespace <> '' AND dashboard = @dashboard AND name > coalesce(@after, '')
            ORDER BY name
            LIMIT @max_count
            """;

        // One probe of the primary key.
        FindApiKeyByName = $"SELECT {ApiKeyColumns} FROM {ApiKeys} WHERE namespace = @namespace AND name = @name";

        RevokeApiKey = $"""
            UPDATE {ApiKeys} SET state = {Number(ApiKeyState.Revoked)}
            WHERE namespace = @namespace AND name = @name AND state = {keyActive}
            """;

        ApiKeyExists = $"SELECT EXISTS (SELECT 1 FROM {ApiKeys} WHERE namespace = @namespace AND name = @name)";

        // A null expiry compares as unknown, so a key that never expires is never marked.
        ExpireApiKeys = $"""
            UPDATE {ApiKeys} SET state = {Number(ApiKeyState.Expired)}
            WHERE namespace = @namespace AND state = {keyActive} AND expires_at <= @expire_until
            """;

        // The primary key (namespace, node, taken_at) is the table's only constraint, so a sample is not inserted only
        // when its node and time are held. A NOT NULL failure still fails the statement.
        InsertNodeSample = $"""
            INSERT INTO {NodeSamples}
                (namespace, node, taken_at, cpu, working_set, gc_heap, thread_pool_queue, in_flight, concurrency, worker_utilisation)
            VALUES (@namespace, @node, @taken_at, @cpu, @working_set, @gc_heap, @thread_pool_queue, @in_flight, @concurrency, @worker_utilisation)
            ON CONFLICT DO NOTHING
            """;

        // BINARY order is byte order over UTF-8, code point order, which is ordinal order but between a character from
        // U+E000 to U+FFFF and one past U+FFFF.
        GetNodeSamples = $"""
            SELECT node, taken_at, cpu, working_set, gc_heap, thread_pool_queue, in_flight, concurrency, worker_utilisation
            FROM {NodeSamples}
            WHERE namespace = @namespace AND taken_at >= @since
            ORDER BY node, taken_at
            """;

        // One range of the primary key per node of the JSON list @nodes, which SQLite walks in key order.
        GetSamplesOfNodes = $"""
            SELECT node, taken_at, cpu, working_set, gc_heap, thread_pool_queue, in_flight, concurrency, worker_utilisation
            FROM {NodeSamples}
            WHERE namespace = @namespace AND node IN (SELECT n.value FROM json_each(@nodes) AS n) AND taken_at >= @since
            ORDER BY node, taken_at
            """;

        RemoveNodeSamples = $"""
            DELETE FROM {NodeSamples}
            WHERE rowid IN (
                SELECT rowid FROM {NodeSamples}
                WHERE namespace = @namespace AND taken_at < @before
                ORDER BY taken_at
                LIMIT @max_count)
            """;

        InsertLaunch = $"""
            INSERT INTO {Launches} (namespace, kind, job_name, job_id, recurring_job_name, launched_by, launched_at)
            VALUES (@namespace, @kind, @job_name, @job_id, @recurring_job_name, @launched_by, @launched_at)
            RETURNING id
            """;

        // The launch @keep places from the newest, and every older one: none when the namespace holds no more than @keep.
        PruneLaunches = $"""
            DELETE FROM {Launches}
            WHERE namespace = @namespace
                AND id <= (SELECT id FROM {Launches} WHERE namespace = @namespace ORDER BY id DESC LIMIT 1 OFFSET @keep)
            """;

        GetLaunches = $"""
            SELECT id, kind, job_name, job_id, recurring_job_name, launched_by, launched_at FROM {Launches}
            WHERE namespace = @namespace
            ORDER BY id DESC
            LIMIT @max_count
            """;

        // The namespace's first tag past the one given, found through job_index's key, which skips the given tag's entries.
        string NextTag(string previous) => $"""
            SELECT x.value FROM {JobIndex} AS x
            WHERE x.index_name = '{IJobIndex.TagIndex}' AND x.value > {previous} AND x.namespace = @namespace
            ORDER BY x.value
            LIMIT 1
            """;

        // The page's tags are found one at a time, each by NextTag from the one before, so the page reads no entry of a tag
        // outside it; one more tells whether a tag follows, and is not counted. The counts walk the page's tags' entries
        // through the key, in tag order so the grouping needs no sort, and probe each entry's job by its id. Entries are
        // the namespace's by their own column, as CountIndex counts them; an entry whose job is gone counts in jobs alone.
        GetTagSummaries = $"""
            WITH RECURSIVE tags (tag, position) AS (
                SELECT ({NextTag("coalesce(@after, '')")}), 1
                UNION ALL
                SELECT ({NextTag("tags.tag")}), tags.position + 1
                FROM tags
                WHERE tags.tag IS NOT NULL AND tags.position <= @size
            )
            SELECT tags.tag, coalesce(counts.jobs, 0), coalesce(counts.succeeded, 0), coalesce(counts.dead_lettered, 0)
            FROM tags
            LEFT JOIN (
                SELECT x.value AS tag, count(*) AS jobs,
                    coalesce(sum(j.state = {succeeded}), 0) AS succeeded,
                    coalesce(sum(j.state = {deadLettered}), 0) AS dead_lettered
                FROM {JobIndex} AS x
                LEFT JOIN {jobs} AS j ON j.id = {StoreIdOf("x.job_id")} AND j.namespace = @namespace
                WHERE x.index_name = '{IJobIndex.TagIndex}' AND x.namespace = @namespace
                    AND x.value IN (SELECT p.tag FROM tags AS p WHERE p.position <= @size)
                GROUP BY x.value
            ) AS counts ON counts.tag = tags.tag
            WHERE tags.tag IS NOT NULL
            ORDER BY tags.position
            """;

        // Bounded by the settings and the processing jobs, read whole so the store can order them ordinally.
        GetThrottleKeyNames = $"""
            SELECT t.key FROM {Throttles} AS t
            UNION
            SELECT j.concurrency_key FROM {jobs} AS j WHERE j.state = {processing} AND j.concurrency_key IS NOT NULL
            """;

        // Each key's own seeks: a join over the page's keys would read the waiting jobs of every key. Running counts every
        // namespace's holders, as a claim judges the Max; holders and waiting are the namespace's. The waiting jobs are
        // found through jobs_enqueued_concurrency_key, which leads with the key: a key's waiting jobs of every namespace
        // are read.
        var waitingFor = $"""
            FROM {jobs} AS e
            WHERE e.state = {enqueued} AND e.concurrency_key IS NOT NULL AND e.concurrency_key = keys.key AND e.namespace = @namespace
            """;
        GetThrottleKeys = $"""
            WITH keys AS MATERIALIZED (SELECT k.key AS position, k.value AS key FROM json_each(@keys) AS k)
            SELECT keys.key, t.concurrency_key_max, t.rate_limit, t.window_ticks, t.sliding,
                (SELECT count(*) FROM {jobs} AS r
                    WHERE r.state = {processing} AND r.concurrency_key IS NOT NULL AND r.concurrency_key = keys.key) AS running,
                (SELECT json_group_array(h.id ORDER BY h.id) FROM (
                    SELECT h.id FROM {jobs} AS h
                    WHERE h.state = {processing} AND h.concurrency_key IS NOT NULL AND h.concurrency_key = keys.key
                        AND h.namespace = @namespace
                    ORDER BY h.id
                    LIMIT {ThrottleKeyState.MaxListedHolders}) AS h) AS holders,
                (SELECT count(*) {waitingFor}) AS waiting,
                (SELECT e.enqueued_at {waitingFor} ORDER BY e.enqueued_at LIMIT 1) AS waiting_since
            FROM keys
            LEFT JOIN {Throttles} AS t ON t.key = keys.key
            ORDER BY keys.position
            """;
    }

    /// <summary>The version table's name as SQLite's catalog keeps it, for <see cref="TableExists"/>.</summary>
    public string StoreStateTableName { get; }

    /// <summary>The recurring jobs' table name as SQLite's catalog keeps it, for <see cref="TableExists"/>.</summary>
    public string RecurringJobsTableName { get; }

    // Each table's name, quoted: see the migrations for what each holds.
    public string StoreState { get; }

    public string Counters { get; }

    public string Jobs { get; }

    public string JobTransitions { get; }

    public string JobIndex { get; }

    public string JobLogLines { get; }

    public string Batches { get; }

    public string Queues { get; }

    public string Throttles { get; }

    public string ThrottleStarts { get; }

    public string Nodes { get; }

    public string RecurringJobs { get; }

    public string RecurringOccurrences { get; }

    public string RecurringOutcomes { get; }

    public string RecurringMisses { get; }

    public string NotificationLease { get; }

    public string NotificationRuleSet { get; }

    public string NotificationRules { get; }

    public string NotificationDeliveries { get; }

    public string NotificationRuleCooldowns { get; }

    public string NotificationRuleVersions { get; }

    public string NotificationEventMarks { get; }

    public string NotificationRateProgress { get; }

    public string NotificationRateTotals { get; }

    public string NotificationRateCounts { get; }

    public string ApiKeys { get; }

    public string NodeSamples { get; }

    public string Launches { get; }

    public string StoredVersion { get; }

    /// <summary>
    /// Issues the next <c>@count</c> values of the counter <c>@counter</c>: one row with the last of them. Run inside a
    /// write transaction, so no value is issued twice.
    /// </summary>
    public string NextCounter { get; }

    public string GetJob { get; }

    /// <summary>Stores one job, unless an active job holds its unique key: one row with its id, or none.</summary>
    public string InsertJob { get; }

    /// <summary>Records the first transitions of the jobs just stored, and files them in the secondary index: two statements.</summary>
    public string RecordCreated { get; }

    public string InsertTransition { get; }

    public string FindHolder { get; }

    public string FindHolders { get; }

    public string Reschedule { get; }

    public string InsertJobs { get; }

    public string GetDueJobs { get; }

    public string GetNextDueTimes { get; }

    public string MoveJob { get; }

    public string HasClaimableJob { get; }

    public string ClaimCandidate { get; }

    public string JudgeClaimById { get; }

    public string IsEnqueued { get; }

    public string TakeJob { get; }

    public string RecordStart { get; }

    public string RenewLease { get; }

    public string MarkJobSucceeded { get; }

    public string MarkJobSucceededWithResult { get; }

    public string GetJobResult { get; }

    public string MarkJobFailed { get; }

    public string MarkJobCancelled { get; }

    /// <summary>Records the outcome of the job <c>@job_id</c> when it is a finished job of an occurrence.</summary>
    public string RecordOutcome { get; }

    public string RecordSkipOutcome { get; }

    public string GetJobHistory { get; }

    public string GetExpiredLeases { get; }

    public string RecoverLease { get; }

    public string ReleaseJob { get; }

    public string GetJobForChange { get; }

    public string CancelJob { get; }

    public string RequestCancellation { get; }

    public string GetCancellationRequests { get; }

    public string RecordDetachment { get; }

    public string FindOtherHolder { get; }

    public string RequeueJob { get; }

    public string QueryDeadLetteredJobsByTag { get; }

    public string DeleteJob { get; }

    public string GetQueue { get; }

    public string UpsertQueue { get; }

    public string DeleteQueue { get; }

    public string SetMaintenance { get; }

    public string GetMaintenance { get; }

    public string GetQueues { get; }

    public string RecordHeartbeat { get; }

    public string RecordNodeStopped { get; }

    public string GetUnroutableJobs { get; }

    public string GetStaleJobs { get; }

    public string GetNodes { get; }

    /// <summary>
    /// The namespace's nodes after <c>@after</c> (null for the first) with a heartbeat at or after <c>@heartbeat_since</c>
    /// or a sample at or after <c>@sample_since</c> (null for none), by node in byte order, at most <c>@max_count</c>: each
    /// node, then its record in <see cref="GetNodes"/>'s other columns, null for a node without one.
    /// </summary>
    public string GetSeenNodePage { get; }

    /// <summary>The latest heartbeat of the namespace's nodes; null for none.</summary>
    public string GetLatestHeartbeat { get; }

    public string GetSchedulingLag { get; }

    public string GetQueueDepths { get; }

    /// <summary>
    /// The queues after <c>@after</c> (null for the first) in byte order, at most <c>@max_count</c>, that hold an enqueued
    /// job of the namespace or have a setting: each queue, its enqueued jobs of the namespace, whether it is paused and
    /// its limit.
    /// </summary>
    public string GetQueuePage { get; }

    public string GetRecentCounts { get; }

    public string GetStateCounts { get; }

    public string QueryJobsByIndex { get; }

    public string GetRecurringJobs { get; }

    public string AddRecurringJob { get; }

    public string RecurringJobNamespace { get; }

    public string ReplaceRecurringJob { get; }

    public string RemoveRecurringJob { get; }

    public string GetDueRecurringJobs { get; }

    /// <summary>The namespace's recurring jobs after <c>@after</c> (null for the first), by name in byte order, at most <c>@max_count</c>.</summary>
    public string GetRecurringJobPage { get; }

    public string GetRecurringJob { get; }

    public string GetOpenOccurrences { get; }

    public string InsertOccurrence { get; }

    public string GetWaitingOccurrenceJob { get; }

    public string LinkOccurrence { get; }

    public string GetWaitingOccurrences { get; }

    public string SkipOccurrences { get; }

    public string GetNamesWithWaitingOccurrences { get; }

    public string RecurringJobExists { get; }

    public string GetOccurrences { get; }

    public string GetLatestOccurrences { get; }

    public string GetLastOutcome { get; }

    /// <summary>The outcomes of the names of the JSON list <c>@names</c> held by the namespace, in <see cref="GetLastOutcome"/>'s columns and then the name.</summary>
    public string GetLastOutcomes { get; }

    public string InsertMiss { get; }

    public string GetMisses { get; }

    public string RemoveExpiredMisses { get; }

    public string AddIndexEntry { get; }

    public string RemoveIndexEntry { get; }

    public string QueryIndex { get; }

    public string CountIndex { get; }

    public string GetHeldTags { get; }

    public string AddJobTag { get; }

    public string GetHeldLog { get; }

    public string InsertLogLine { get; }

    public string SetLogSize { get; }

    public string GetJobLog { get; }

    public string SetJobProgress { get; }

    public string GetExpiredJobs { get; }

    public string RemoveJobs { get; }

    public string UnindexJobs { get; }

    public string GetResolutions { get; }

    public string GetOrphans { get; }

    public string GetMemberBatches { get; }

    public string DecideBatch { get; }

    public string MoveBatch { get; }

    public string GetReleasedContinuations { get; }

    public string GetThrottle { get; }

    public string UpsertThrottle { get; }

    public string DeleteThrottle { get; }

    public string DeleteThrottleStarts { get; }

    public string GetThrottles { get; }

    public string InsertBatch { get; }

    public string SetBatchMembers { get; }

    public string GetBatch { get; }

    public string GetRemovableBatches { get; }

    public string RemoveBatch { get; }

    public string RemoveMembers { get; }

    public string InsertApiKey { get; }

    /// <summary>The key of the namespace with the hash <c>@key_hash</c>, in the order <see cref="SqliteJobStore"/> reads it; no row when none.</summary>
    public string FindApiKey { get; }

    public string GetApiKeys { get; }

    /// <summary>The namespace's API keys after <c>@after</c> (null for the first), by name, at most <c>@max_count</c>.</summary>
    public string GetApiKeyPage { get; }

    public string FindApiKeyByName { get; }

    /// <summary>Marks the namespace's key <c>@name</c> revoked when it is active: one changed row, or none.</summary>
    public string RevokeApiKey { get; }

    public string ApiKeyExists { get; }

    /// <summary>Marks every active key of the namespace whose expiry is at or before <c>@expire_until</c> expired.</summary>
    public string ExpireApiKeys { get; }

    public string InsertNodeSample { get; }

    /// <summary>The namespace's samples taken at or after <c>@since</c>, in the order <see cref="SqliteJobStore"/> reads them, by node and then time.</summary>
    public string GetNodeSamples { get; }

    /// <summary><see cref="GetNodeSamples"/> of the nodes of the JSON list <c>@nodes</c> only.</summary>
    public string GetSamplesOfNodes { get; }

    /// <summary>Removes up to <c>@max_count</c> of the namespace's samples taken before <c>@before</c>, the oldest first.</summary>
    public string RemoveNodeSamples { get; }

    /// <summary>Stores a launch in the namespace; one row, its id.</summary>
    public string InsertLaunch { get; }

    /// <summary>Removes the namespace's launches other than the newest <c>@keep</c> by id.</summary>
    public string PruneLaunches { get; }

    /// <summary>The namespace's newest <c>@max_count</c> launches, newest first, in the order <see cref="SqliteJobStore"/> reads them.</summary>
    public string GetLaunches { get; }

    /// <summary>
    /// The namespace's tags after <c>@after</c> (null for the first), in byte order: up to <c>@size</c> rows of tag,
    /// entries, succeeded and dead-lettered jobs, then one more tag, whose counts are not read, when another follows.
    /// </summary>
    public string GetTagSummaries { get; }

    /// <summary>Every throttle key: those with a setting and those a processing job of any namespace holds, unordered.</summary>
    public string GetThrottleKeyNames { get; }

    /// <summary>
    /// The state of each key in the JSON array <c>@keys</c>, in its order: the key, its settings, how many processing jobs
    /// of every namespace hold it, a JSON array of the namespace's first holders' ids, and how many of the namespace's
    /// enqueued jobs wait for it and since when.
    /// </summary>
    public string GetThrottleKeys { get; }

    /// <summary>
    /// A rate-limit key's throttle row is exhausted while as many starts as its limit lie in its window at <c>@now</c>:
    /// the fixed window holding it, or one tick after it minus the window for a sliding one, as
    /// <see cref="Throttling.RateLimit"/> decides.
    /// </summary>
    public string RateExhausted(string throttle)
    {
        // A fixed window starts at a whole number of windows since the Unix epoch; the double modulo keeps it whole for
        // a time before the epoch too, where SQLite's % is negative.
        var epoch = DateTimeOffset.UnixEpoch.UtcTicks.ToString(CultureInfo.InvariantCulture);
        return $"""
            {throttle}.rate_limit IS NOT NULL
                AND (SELECT count(*) FROM {ThrottleStarts} AS st
                    WHERE st.key = {throttle}.key AND st.started_at >= CASE WHEN {throttle}.sliding = 1
                        THEN @now - {throttle}.window_ticks + 1
                        ELSE @now - ((@now - {epoch}) % {throttle}.window_ticks + {throttle}.window_ticks) % {throttle}.window_ticks END
                ) >= {throttle}.rate_limit
            """;
    }

    /// <summary>
    /// The job columns in the order <see cref="SqliteJobStore"/> reads them, <see cref="JobColumnCount"/> of them,
    /// each after <paramref name="alias"/> (a table alias with its dot, or empty for a RETURNING clause).
    /// </summary>
    private static string JobColumns(string alias) =>
        $"{alias}id, {alias}name, {alias}queue, {alias}priority, {alias}state, {alias}payload, {alias}created_at, " +
        $"{alias}scheduled_at, {alias}retry_at, {alias}attempt, {alias}max_attempts, {alias}retry_delay_ticks, " +
        $"{alias}timeout_ticks, {alias}lease_owner, {alias}lease_expires_at, {alias}parent_id, {alias}trace_parent, " +
        $"{alias}trace_state, {alias}parameters, {alias}cancel_requested, {alias}lease_token, " +
        $"{alias}unique_key, {alias}occurrence_id, {alias}continuation_condition, {alias}concurrency_key, " +
        $"{alias}rate_limit_key, {alias}long_running, {alias}batch_id, {alias}tags, {alias}correlation_id, " +
        $"{alias}progress, {alias}progress_message, {alias}progress_attempt, {alias}progress_at";

    /// <summary>The batch columns in the order <see cref="SqliteJobStore"/> reads them, <see cref="BatchColumnCount"/> of them.</summary>
    private static string BatchColumns(string alias) =>
        $"{alias}id, {alias}name, {alias}state, {alias}member_count, {alias}created_at";

    /// <summary>
    /// The jobs list for the criteria of <paramref name="query"/> other than a tag and a correlation id, newest first: up
    /// to <c>@size</c> jobs of the namespace below <c>@after_id</c> when <paramref name="afterId"/>, of the state
    /// <c>@state</c>, one of the names <c>@name_0</c> to <c>@name_{n-1}</c> (<paramref name="nameCount"/> distinct
    /// names, at most <see cref="MaxNameWalks"/>) or, when the query has names but <paramref name="nameCount"/> is 0, one
    /// of <c>@names</c>, the queue <c>@queue</c>, the parent <c>@parent_id</c> and created from <c>@from</c> and before
    /// <c>@before</c>, each only where the query gives it.
    /// </summary>
    /// <remarks>
    /// SQLite plans without statistics and cannot use an index through <c>@x IS NULL OR col = @x</c>, so the statement
    /// names only the criteria given and chooses the index that drives it: the parent's, whose jobs are few; else the
    /// name's, a walk per name merged in id order; else the state's; else the queue's; else the creation time's; else
    /// the primary key's, from the cursor. Ids rise with creation time but not strictly, so a creation time range cannot
    /// bound a walk by id: its jobs' ids are read from the index alone and sorted, and only the page's rows are read.
    /// The other criteria are filters, written with a unary + so that SQLite cannot drive by them instead: a guess of its
    /// own read every job of the namespace and sorted them for the unfiltered list. The values stay parameters, and the
    /// text is one of a closed set.
    /// </remarks>
    public string QueryJobs(JobQuery query, int nameCount, bool afterId)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(nameCount, MaxNameWalks);
        var byParent = query.ParentId is not null;
        var byName = !byParent && nameCount > 0;
        var namesFilter = query.Names is not null && nameCount == 0 ? "name IN (SELECT value FROM json_each(@names))" : null;
        var byState = !byParent && !byName && query.State is not null;
        var byQueue = !byParent && !byName && !byState && query.Queue is not null;
        var byCreated = !byParent && !byName && !byState && !byQueue && (query.CreatedFrom is not null || query.CreatedBefore is not null);
        var byKey = !byParent && !byName && !byState && !byQueue && !byCreated;

        static string Term(bool drives, string term) => drives ? term : "+" + term;

        if (byCreated)
        {
            // The cursor is a filter on the ids the range's entries end with, so that no walk of the primary key from
            // it is taken instead.
            var range = new List<string> { $"c.namespace = @namespace AND c.{DashboardTerm}" };
            if (afterId)
            {
                range.Add("+c.id < @after_id");
            }

            AddRange(range, "c.created_at", query.CreatedFrom is not null, query.CreatedBefore is not null);
            if (namesFilter is not null)
            {
                range.Add("+c." + namesFilter);
            }

            return $"""
                SELECT {SummaryColumns("j.")}
                FROM {Jobs} AS j
                WHERE j.id IN (
                    SELECT c.id FROM {Jobs} AS c
                    WHERE {string.Join(" AND ", range)}
                    ORDER BY c.id DESC
                    LIMIT @size)
                ORDER BY j.id DESC
                LIMIT @size
                """;
        }

        var filters = new List<string> { Term(byName || byState || byQueue, "j.namespace = @namespace") };
        if (!byKey)
        {
            filters.Add($"j.{DashboardTerm}");
        }

        if (afterId)
        {
            // Within any index the cursor bounds the walk, by the id each entry ends with.
            filters.Add("j.id < @after_id");
        }

        if (byParent)
        {
            filters.Add("j.parent_id = @parent_id AND j.parent_id IS NOT NULL");
        }

        if (query.State is not null)
        {
            filters.Add(Term(byState, "j.state = @state"));
        }

        if (query.Queue is not null)
        {
            filters.Add(Term(byQueue, "j.queue = @queue"));
        }

        if (namesFilter is not null)
        {
            filters.Add("+j." + namesFilter);
        }

        AddRange(filters, "+j.created_at", query.CreatedFrom is not null, query.CreatedBefore is not null);

        string Select(IEnumerable<string> terms) => $"""
            SELECT {SummaryColumns("j.")}
            FROM {Jobs} AS j
            WHERE {string.Join("\n    AND ", terms)}
            """;

        var arms = nameCount == 0
            ? Select(filters)
            : string.Join(
                "\nUNION ALL\n",
                Enumerable.Range(0, nameCount).Select(i => Select(filters.Append(Term(byName, $"j.name = @name_{i}")))));
        return $"""
            {arms}
            ORDER BY id DESC
            LIMIT @size
            """;
    }

    /// <summary>
    /// The dead-lettered jobs of the namespace <paramref name="query"/> matches, for a query without a tag, oldest id
    /// first: up to <c>@size</c> above <c>@after_id</c> when <paramref name="afterId"/>, of one of the names
    /// <c>@names</c>, the queue <c>@queue</c>, and dead-lettered from <c>@from</c> and before <c>@before</c>, each only
    /// where the query gives it.
    /// </summary>
    /// <remarks>
    /// The page is a walk of jobs_by_state's dead letters from the cursor; the other criteria are filters, written with a
    /// unary + so that SQLite, which plans without statistics, keeps to it. A dead-lettered job's latest transition is the
    /// one into DeadLettered; it is read only for a time bound.
    /// </remarks>
    public string QueryDeadLetteredJobs(DeadLetterQuery query, bool afterId)
    {
        ArgumentNullException.ThrowIfNull(query);
        var filters = new List<string> { $"j.namespace = @namespace AND j.state = {Number(JobState.DeadLettered)} AND j.{DashboardTerm}" };
        if (afterId)
        {
            filters.Add("j.id > @after_id");
        }

        if (query.Names is not null)
        {
            filters.Add("+j.name IN (SELECT value FROM json_each(@names))");
        }

        if (query.Queue is not null)
        {
            filters.Add("+j.queue = @queue");
        }

        if (query.DeadLetteredFrom is not null)
        {
            filters.Add($"{LatestAt()} >= @from");
        }

        if (query.DeadLetteredBefore is not null)
        {
            filters.Add($"{LatestAt()} < @before");
        }

        return $"""
            SELECT j.id
            FROM {Jobs} AS j
            WHERE {string.Join("\n    AND ", filters)}
            ORDER BY j.id
            LIMIT @size
            """;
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

    /// <summary>The time of the latest transition of the job <c>j</c>.</summary>
    private string LatestAt() => $"(SELECT t.at FROM {JobTransitions} AS t WHERE t.job_id = j.id ORDER BY t.id DESC LIMIT 1)";

    /// <summary>The columns of a job's summary: no payload or parameters, whose size has no bound.</summary>
    private static string SummaryColumns(string alias) =>
        $"{alias}id, {alias}name, {alias}queue, {alias}priority, {alias}state, {alias}created_at, " +
        $"{alias}scheduled_at, {alias}retry_at, {alias}attempt, {alias}max_attempts, {alias}parent_id, " +
        $"{alias}progress, {alias}progress_message, {alias}progress_attempt, {alias}progress_at";

    /// <summary>
    /// The store id an index entry's job id text names, or null when it names none: the entries take any id. Compared
    /// byte by byte, so a 19-digit id past the largest integer names none.
    /// </summary>
    private static string StoreIdOf(string jobId) =>
        $"CASE WHEN length({jobId}) = 19 AND {jobId} NOT GLOB '*[^0-9]*' AND {jobId} <= '9223372036854775807' " +
        $"THEN CAST({jobId} AS INTEGER) END";

    /// <summary>An enum value as the number a statement's text names it by.</summary>
    public static string Number<T>(T value)
        where T : struct, Enum => Convert.ToInt32(value, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture);
}
