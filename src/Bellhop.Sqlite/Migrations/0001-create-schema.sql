-- Every statement is idempotent, so applying this migration again leaves the schema unchanged.
-- SQLite has no schemas: every table and index is named after the configured prefix, "bellhop_jobs" by default.
-- The tables are those of the PostgreSQL store, in SQLite's terms:
-- * Times are INTEGER UTC .NET ticks and durations INTEGER .NET ticks, so a time is kept to the tick and compares as a
--   number. The store's clock is the node's TimeProvider, passed to every statement as a parameter: SQLite's own time
--   functions read the machine clock, which a fake clock cannot drive.
-- * Enums are their numeric value and booleans 0 or 1, in INTEGER columns.
-- * Text compares with SQLite's default BINARY collation, byte by byte over UTF-8, which is PostgreSQL's "C" order.
-- * Arrays and JSON objects are JSON text, which SQLite's built-in JSON functions read.
-- * Ids are INTEGER PRIMARY KEY AUTOINCREMENT, so a committed id is never reused, even after the newest row is
--   deleted. AUTOINCREMENT's sequence and the counters roll back with a transaction: an id drawn in a transaction
--   that rolls back may be drawn again.
-- * Sequences are rows of the counters table, which a write transaction increments.
-- * There are no transaction-id columns: SQLite has one writer at a time, so ids are committed in the order they are
--   drawn, and an event is positioned by its id alone.

-- One row: the schema version and the store-wide maintenance pause.
CREATE TABLE IF NOT EXISTS "{prefix}_store_state" (
    singleton INTEGER PRIMARY KEY CHECK (singleton = 1),
    schema_version INTEGER NOT NULL,
    maintenance_on INTEGER NOT NULL DEFAULT 0
);

INSERT OR IGNORE INTO "{prefix}_store_state" (singleton, schema_version) VALUES (1, 0);

-- The store's counters, in place of PostgreSQL's sequences: each value is the last one issued, so no value is committed twice.
CREATE TABLE IF NOT EXISTS "{prefix}_counters" (
    name TEXT PRIMARY KEY,
    value INTEGER NOT NULL
);

INSERT OR IGNORE INTO "{prefix}_counters" (name, value) VALUES ('enqueue_order', 0), ('lease_tokens', 0), ('recurring_versions', 0);

CREATE TABLE IF NOT EXISTS "{prefix}_jobs" (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    namespace TEXT NOT NULL,
    name TEXT NOT NULL,
    queue TEXT NOT NULL,
    priority INTEGER NOT NULL,
    state INTEGER NOT NULL,
    payload TEXT NOT NULL,
    created_at INTEGER NOT NULL,
    scheduled_at INTEGER NULL,
    retry_at INTEGER NULL,
    enqueued_at INTEGER NULL,
    enqueue_order INTEGER NULL,
    attempt INTEGER NOT NULL DEFAULT 0,
    max_attempts INTEGER NOT NULL,
    -- A JSON array of ticks.
    retry_delay_ticks TEXT NOT NULL,
    timeout_ticks INTEGER NOT NULL,
    lease_owner TEXT NULL,
    lease_token TEXT NULL,
    lease_expires_at INTEGER NULL,
    parent_id TEXT NULL,
    trace_parent TEXT NULL,
    trace_state TEXT NULL,
    -- A JSON object of string values.
    parameters TEXT NOT NULL DEFAULT '{}',
    -- Whether a processing job's cancellation was requested; kept after the job leaves processing.
    cancel_requested INTEGER NOT NULL DEFAULT 0,
    -- The job's unique key, compared ordinally; null for a job without one.
    unique_key TEXT NULL,
    -- The recurring occurrence whose start created the job; null for a job created any other way.
    occurrence_id INTEGER NULL,
    -- Which outcome of its parent (parent_id) releases a continuation, as ContinuationCondition's value; null for any other job.
    continuation_condition INTEGER NULL,
    -- The job's concurrency key and rate-limit key, compared ordinally; null for none.
    concurrency_key TEXT NULL,
    rate_limit_key TEXT NULL,
    -- Whether the job counts against the claiming worker's LongRunning limit.
    long_running INTEGER NOT NULL DEFAULT 0,
    -- The result of the job's last success: null with result_size set when it was dropped for being larger than
    -- ResultSizeLimit; result_size is its size in UTF-8 bytes. Both null when the job has none.
    result TEXT NULL,
    result_size INTEGER NULL,
    -- The batch a job is a member of (continuation_condition null) or, for a batch continuation, the batch it continues.
    -- No foreign key: a batch continuation keeps the id once its batch is removed.
    batch_id INTEGER NULL,
    -- A JSON array of the job's tags, each 'key' or 'key:value', distinct and in the order they were first set.
    tags TEXT NOT NULL DEFAULT '[]',
    -- The job's correlation id, never changed once stored.
    correlation_id TEXT NULL,
    -- The latest progress the job's handler reported, with the job's attempt and the store's time; null until reported.
    progress REAL NULL,
    progress_message TEXT NULL,
    progress_attempt INTEGER NULL,
    progress_at INTEGER NULL,
    -- The sum of the sizes of the job's log lines, and whether lines written after the last one were dropped.
    log_size INTEGER NOT NULL DEFAULT 0,
    log_truncated INTEGER NOT NULL DEFAULT 0
);

-- A partial index serves a query only when the query's WHERE names the same terms, so the store's statements repeat
-- each predicate below exactly, states as literal numbers.

-- Claims: a namespace's waiting jobs of a queue in claim order.
CREATE INDEX IF NOT EXISTS "{prefix}_jobs_enqueued" ON "{prefix}_jobs" (queue, namespace, priority DESC, enqueue_order)
    WHERE state = 1;
-- Promotion: scheduled jobs by scheduledAt and failed jobs by retryAt.
CREATE INDEX IF NOT EXISTS "{prefix}_jobs_scheduled" ON "{prefix}_jobs" (scheduled_at, id) WHERE state = 0;
CREATE INDEX IF NOT EXISTS "{prefix}_jobs_failed" ON "{prefix}_jobs" (retry_at, id) WHERE state = 4;
-- Lease recovery and queue concurrency limits: the processing jobs.
CREATE INDEX IF NOT EXISTS "{prefix}_jobs_processing" ON "{prefix}_jobs" (lease_expires_at, id) WHERE state = 2;
CREATE INDEX IF NOT EXISTS "{prefix}_jobs_processing_queue" ON "{prefix}_jobs" (queue) WHERE state = 2;
-- A node's cancellation check, every poll while it runs jobs: its processing jobs. Without it SQLite's planner, which
-- has no statistics, walks the whole table in id order.
CREATE INDEX IF NOT EXISTS "{prefix}_jobs_processing_owner" ON "{prefix}_jobs" (lease_owner, id) WHERE state = 2;
-- Unroutable marking and scheduling lag: the waiting jobs by when they entered Enqueued.
CREATE INDEX IF NOT EXISTS "{prefix}_jobs_enqueued_at" ON "{prefix}_jobs" (enqueued_at, id) WHERE state = 1;
-- Returning unroutable jobs when a node with their handler arrives.
CREATE INDEX IF NOT EXISTS "{prefix}_jobs_unroutable" ON "{prefix}_jobs" (name, id) WHERE state = 8;

-- At most one active job (Scheduled, Enqueued, Processing, Failed, Awaiting, Unroutable) of a namespace holds a unique
-- key. The index, not a read before the write, decides.
CREATE UNIQUE INDEX IF NOT EXISTS "{prefix}_jobs_unique_key" ON "{prefix}_jobs" (namespace, unique_key)
    WHERE unique_key IS NOT NULL AND state IN (0, 1, 2, 4, 7, 8);

-- The unfinished and Unroutable jobs of occurrences: the ones that can hold back or be superseded by a later occurrence.
CREATE INDEX IF NOT EXISTS "{prefix}_jobs_open_occurrence" ON "{prefix}_jobs" (occurrence_id)
    WHERE occurrence_id IS NOT NULL AND state IN (0, 1, 2, 4, 7, 8);
-- Occurrences' jobs in the order rules read them.
CREATE INDEX IF NOT EXISTS "{prefix}_jobs_occurrence_starts" ON "{prefix}_jobs" (id) WHERE occurrence_id IS NOT NULL;

-- The awaiting continuations of each parent, which the parent's outcome resolves in the same write.
CREATE INDEX IF NOT EXISTS "{prefix}_jobs_awaiting_continuations" ON "{prefix}_jobs" (parent_id)
    WHERE state = 7 AND continuation_condition IS NOT NULL;

-- A claim counts the processing jobs of each concurrency key, and the processing LongRunning jobs of its node.
CREATE INDEX IF NOT EXISTS "{prefix}_jobs_processing_concurrency_key" ON "{prefix}_jobs" (concurrency_key)
    WHERE state = 2 AND concurrency_key IS NOT NULL;
CREATE INDEX IF NOT EXISTS "{prefix}_jobs_processing_long_running" ON "{prefix}_jobs" (lease_owner)
    WHERE state = 2 AND long_running = 1;
-- The waiting jobs with a throttle key in each queue.
CREATE INDEX IF NOT EXISTS "{prefix}_jobs_enqueued_throttled" ON "{prefix}_jobs" (queue, name)
    WHERE state = 1 AND (concurrency_key IS NOT NULL OR rate_limit_key IS NOT NULL);
-- The jobs waiting on each throttle key, by when they entered Enqueued.
CREATE INDEX IF NOT EXISTS "{prefix}_jobs_enqueued_concurrency_key" ON "{prefix}_jobs" (concurrency_key, enqueued_at)
    WHERE state = 1 AND concurrency_key IS NOT NULL;
CREATE INDEX IF NOT EXISTS "{prefix}_jobs_enqueued_rate_limit_key" ON "{prefix}_jobs" (rate_limit_key, enqueued_at)
    WHERE state = 1 AND rate_limit_key IS NOT NULL;

-- A member's finish probes its batch's members by state.
CREATE INDEX IF NOT EXISTS "{prefix}_jobs_batch_members" ON "{prefix}_jobs" (batch_id, state)
    WHERE batch_id IS NOT NULL AND continuation_condition IS NULL;
-- The awaiting batch continuations of each batch, which its move releases and its removal cancels.
CREATE INDEX IF NOT EXISTS "{prefix}_jobs_awaiting_batch_continuations" ON "{prefix}_jobs" (batch_id)
    WHERE state = 7 AND continuation_condition IN (3, 4);

-- The foreign keys below cascade only on a connection with foreign keys on, which every connection of the store has.
CREATE TABLE IF NOT EXISTS "{prefix}_job_transitions" (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    job_id INTEGER NOT NULL REFERENCES "{prefix}_jobs" (id) ON DELETE CASCADE,
    from_state INTEGER NULL,
    to_state INTEGER NOT NULL,
    at INTEGER NOT NULL,
    node TEXT NOT NULL,
    reason INTEGER NOT NULL,
    exception_type TEXT NULL,
    message TEXT NULL,
    stack_trace TEXT NULL,
    -- The lease token of the claim a Claimed transition records, so an attempt can be found by its claim.
    lease_token TEXT NULL,
    -- On a Claimed transition: why that attempt's handler kept running without its claim (AttemptDetachment), or null.
    detachment INTEGER NULL,
    -- The job's attempt number on a transition that ended a failed attempt; null on every other transition.
    attempt INTEGER NULL
);

CREATE INDEX IF NOT EXISTS "{prefix}_job_transitions_job" ON "{prefix}_job_transitions" (job_id, id);
-- The events rules watch, in the order evaluations read them: dead-letters, and failed attempts by attempt number.
CREATE INDEX IF NOT EXISTS "{prefix}_job_transitions_dead_lettered" ON "{prefix}_job_transitions" (id) WHERE to_state = 5;
CREATE INDEX IF NOT EXISTS "{prefix}_job_transitions_failed_attempts" ON "{prefix}_job_transitions" (attempt, id)
    WHERE reason IN (6, 7, 8, 9, 11, 16);

-- The secondary index. An entry is not tied to a job record, so job_id is the id as text, with no foreign key.
CREATE TABLE IF NOT EXISTS "{prefix}_job_index" (
    index_name TEXT NOT NULL,
    value TEXT NOT NULL,
    job_id TEXT NOT NULL,
    namespace TEXT NOT NULL,
    PRIMARY KEY (index_name, value, job_id)
);

-- A job's index entries by its id, which deleting a job, retention and the removal of batches delete them by.
CREATE INDEX IF NOT EXISTS "{prefix}_job_index_job" ON "{prefix}_job_index" (job_id);

-- A job's captured log lines, from every attempt, numbered from 1 in the order they were written. A line's properties
-- are two JSON arrays, its keys and its values at the same positions; a value may be null.
CREATE TABLE IF NOT EXISTS "{prefix}_job_log_lines" (
    job_id INTEGER NOT NULL REFERENCES "{prefix}_jobs" (id) ON DELETE CASCADE,
    line_no INTEGER NOT NULL,
    attempt INTEGER NOT NULL,
    logged_at INTEGER NOT NULL,
    level INTEGER NOT NULL,
    category TEXT NOT NULL,
    message TEXT NOT NULL,
    property_keys TEXT NOT NULL,
    property_values TEXT NOT NULL,
    exception TEXT NULL,
    size INTEGER NOT NULL,
    PRIMARY KEY (job_id, line_no)
);

-- A batch: its name, a label; its state, as BatchState's value; and how many members it was created with.
CREATE TABLE IF NOT EXISTS "{prefix}_batches" (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    namespace TEXT NOT NULL,
    name TEXT NOT NULL,
    state INTEGER NOT NULL,
    member_count INTEGER NOT NULL,
    created_at INTEGER NOT NULL
);

-- The batches that removal can take: every one that is no longer open.
CREATE INDEX IF NOT EXISTS "{prefix}_batches_finished" ON "{prefix}_batches" (id) WHERE state <> 0;

-- Only the queues that are paused or have a concurrency limit.
CREATE TABLE IF NOT EXISTS "{prefix}_queues" (
    name TEXT PRIMARY KEY,
    is_paused INTEGER NOT NULL,
    concurrency_limit INTEGER NULL
);

-- The operators' settings of each throttle key: a concurrency key's Max (1 when null) and a rate-limit key's limit,
-- its window in .NET ticks and whether the window slides. A key has a row only while something is set.
CREATE TABLE IF NOT EXISTS "{prefix}_throttles" (
    key TEXT PRIMARY KEY,
    concurrency_key_max INTEGER NULL CHECK (concurrency_key_max >= 1),
    rate_limit INTEGER NULL CHECK (rate_limit >= 1),
    window_ticks INTEGER NULL CHECK (window_ticks >= 10000 AND window_ticks % 10000 = 0 AND window_ticks <= 25920000000000),
    sliding INTEGER NULL,
    CHECK ((rate_limit IS NULL) = (window_ticks IS NULL) AND (rate_limit IS NULL) = (sliding IS NULL)),
    CHECK (concurrency_key_max IS NOT NULL OR rate_limit IS NOT NULL)
);

-- The recorded starts of each rate-limited key: only its latest rate_limit of them are kept, and none once the key's
-- rate limit is removed.
CREATE TABLE IF NOT EXISTS "{prefix}_throttle_starts" (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    key TEXT NOT NULL,
    started_at INTEGER NOT NULL
);

CREATE INDEX IF NOT EXISTS "{prefix}_throttle_starts_key" ON "{prefix}_throttle_starts" (key, started_at, id);

-- names is a JSON array of the job names the node handles, recurring_jobs a JSON array of the recurring jobs it declares.
CREATE TABLE IF NOT EXISTS "{prefix}_nodes" (
    node TEXT PRIMARY KEY,
    namespace TEXT NOT NULL,
    names TEXT NOT NULL,
    recurring_jobs TEXT NOT NULL,
    last_heartbeat_at INTEGER NOT NULL,
    -- When the node recorded that it stopped cleanly, after its latest heartbeat; a heartbeat sets it back to null.
    stopped_at INTEGER NULL
);

-- Lost nodes by their latest heartbeat.
CREATE INDEX IF NOT EXISTS "{prefix}_nodes_heartbeat" ON "{prefix}_nodes" (last_heartbeat_at, node);

-- version comes from the recurring_versions counter. active_from and active_until bound the validity window; null for
-- no bound.
CREATE TABLE IF NOT EXISTS "{prefix}_recurring_jobs" (
    name TEXT PRIMARY KEY,
    namespace TEXT NOT NULL,
    origin INTEGER NOT NULL,
    state INTEGER NOT NULL,
    state_before_orphan INTEGER NULL,
    job_name TEXT NOT NULL,
    schedule TEXT NOT NULL,
    time_mode INTEGER NOT NULL,
    time_zone TEXT NULL,
    misfire_policy INTEGER NOT NULL,
    overlap_policy INTEGER NOT NULL,
    orphan_policy INTEGER NOT NULL,
    allow_runtime_override INTEGER NOT NULL,
    payload TEXT NULL,
    definition_hash TEXT NULL,
    next_run_at INTEGER NULL,
    version INTEGER NOT NULL,
    max_queued_occurrences INTEGER NOT NULL DEFAULT 1,
    max_run_all_occurrences INTEGER NOT NULL DEFAULT 1,
    active_from INTEGER NULL,
    active_until INTEGER NULL
);

-- Triggers find the active recurring jobs that are due by NextRunAt.
CREATE INDEX IF NOT EXISTS "{prefix}_recurring_jobs_next_run" ON "{prefix}_recurring_jobs" (next_run_at, name) WHERE state = 0;

-- Every occurrence of a recurring job, kept by name after the job is removed. A waiting occurrence keeps the job it
-- enqueues when it starts (retry_delay_ticks, tags and parameters as JSON); those columns are null once it started or
-- was skipped.
CREATE TABLE IF NOT EXISTS "{prefix}_recurring_occurrences" (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    namespace TEXT NOT NULL,
    name TEXT NOT NULL,
    state INTEGER NOT NULL,
    skip_reason INTEGER NULL,
    scheduled_for INTEGER NOT NULL,
    job_id INTEGER NULL,
    job_name TEXT NULL,
    payload TEXT NULL,
    queue TEXT NULL,
    priority INTEGER NULL,
    max_attempts INTEGER NULL,
    retry_delay_ticks TEXT NULL,
    timeout_ticks INTEGER NULL,
    parent_id TEXT NULL,
    trace_parent TEXT NULL,
    trace_state TEXT NULL,
    concurrency_key TEXT NULL,
    rate_limit_key TEXT NULL,
    long_running INTEGER NULL,
    tags TEXT NULL,
    correlation_id TEXT NULL,
    parameters TEXT NULL
);

CREATE INDEX IF NOT EXISTS "{prefix}_recurring_occurrences_name" ON "{prefix}_recurring_occurrences" (name, id);
-- Starting waiting occurrences finds the names that have one.
CREATE INDEX IF NOT EXISTS "{prefix}_recurring_occurrences_waiting" ON "{prefix}_recurring_occurrences" (name, id) WHERE state = 0;

-- The outcome last recorded for each recurring job name.
CREATE TABLE IF NOT EXISTS "{prefix}_recurring_outcomes" (
    name TEXT PRIMARY KEY,
    namespace TEXT NOT NULL,
    kind INTEGER NOT NULL,
    occurrence_id INTEGER NOT NULL,
    scheduled_for INTEGER NOT NULL,
    job_id INTEGER NULL,
    skip_reason INTEGER NULL,
    at INTEGER NOT NULL
);

-- The records of missed instants. The occurrences a write created for them are kept as they were decided, as JSON
-- arrays with one element per occurrence. Rules read them in id order through the primary key.
CREATE TABLE IF NOT EXISTS "{prefix}_recurring_misses" (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    namespace TEXT NOT NULL,
    name TEXT NOT NULL,
    first_missed INTEGER NOT NULL,
    last_missed INTEGER NOT NULL,
    missed_count INTEGER NOT NULL,
    dropped_count INTEGER NOT NULL,
    dropped_by INTEGER NULL,
    recorded_at INTEGER NOT NULL,
    occurrence_ids TEXT NOT NULL,
    occurrence_states TEXT NOT NULL,
    occurrence_skip_reasons TEXT NOT NULL,
    occurrence_scheduled_for TEXT NOT NULL,
    occurrence_job_ids TEXT NOT NULL
);

-- Retention removes the oldest records first.
CREATE INDEX IF NOT EXISTS "{prefix}_recurring_misses_recorded" ON "{prefix}_recurring_misses" (recorded_at, id);

-- The notification lease: at most one row. It is held up to and including expires_at; its token comes from the
-- lease_tokens counter that job leases use, so no token is ever issued twice. A released lease has no row.
CREATE TABLE IF NOT EXISTS "{prefix}_notification_lease" (
    id INTEGER PRIMARY KEY CHECK (id = 1),
    token TEXT NOT NULL,
    node TEXT NOT NULL,
    expires_at INTEGER NOT NULL
);

-- Who published the notification rules below, and when: at most one row, absent until rules are first published.
CREATE TABLE IF NOT EXISTS "{prefix}_notification_rule_set" (
    id INTEGER PRIMARY KEY CHECK (id = 1),
    node TEXT NOT NULL,
    published_at INTEGER NOT NULL
);

-- The notification rules the lease holder last published; durations in .NET ticks. "trigger" is quoted, being one of
-- SQLite's keywords.
CREATE TABLE IF NOT EXISTS "{prefix}_notification_rules" (
    name TEXT PRIMARY KEY,
    "trigger" INTEGER NOT NULL,
    channel TEXT NOT NULL,
    threshold REAL NULL,
    window_ticks INTEGER NULL,
    tolerance_ticks INTEGER NULL,
    template TEXT NULL,
    cooldown_ticks INTEGER NOT NULL,
    origin INTEGER NOT NULL,
    overrides_configuration INTEGER NOT NULL
);

-- Every notification delivery, by id in creation order; node is the lease holder that last wrote it.
CREATE TABLE IF NOT EXISTS "{prefix}_notification_deliveries" (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    rule TEXT NOT NULL,
    subject TEXT NOT NULL,
    state INTEGER NOT NULL,
    is_test INTEGER NOT NULL,
    is_digest INTEGER NOT NULL,
    attempts INTEGER NOT NULL,
    created_at INTEGER NOT NULL,
    updated_at INTEGER NOT NULL,
    node TEXT NOT NULL,
    -- When a pending delivery is next due. No default: the store writes it from its clock with every delivery.
    next_attempt_at INTEGER NOT NULL,
    -- Why its last failed attempt failed, naming at most the channel's host; null while no attempt has failed.
    last_error TEXT NULL,
    -- The end of the subject cooldown that a delivery created Pending by a rule's firing opened; null for every other.
    cooldown_ends_at INTEGER NULL,
    -- The rule cooldown a delivery was created in. No foreign key: a rule cooldown's row goes once it has ended.
    rule_cooldown INTEGER NULL,
    -- Whether the rule's cap, not a subject cooldown, suppressed the delivery.
    is_capped INTEGER NOT NULL DEFAULT 0,
    -- What a digest says: the deliveries the cap suppressed, their distinct subjects, and a JSON array of the first of
    -- those subjects. Null for every other delivery.
    digest_deliveries INTEGER NULL,
    digest_subject_count INTEGER NULL,
    digest_subjects TEXT NULL
);

-- The pending (state 0) deliveries in the order the sender reads the due ones: earliest due first, then by id.
CREATE INDEX IF NOT EXISTS "{prefix}_notification_deliveries_due" ON "{prefix}_notification_deliveries" (next_attempt_at, id)
    WHERE state = 0;
-- The latest deliveries of one state, newest first; the latest of every state are read by the primary key.
CREATE INDEX IF NOT EXISTS "{prefix}_notification_deliveries_by_state" ON "{prefix}_notification_deliveries" (state, id);
-- The latest subject cooldown of a rule and subject, the only one that can be open.
CREATE INDEX IF NOT EXISTS "{prefix}_notification_deliveries_subject_cooldowns" ON "{prefix}_notification_deliveries" (rule, subject, id)
    WHERE cooldown_ends_at IS NOT NULL;
-- The deliveries the cap suppressed in a rule cooldown, for its digest.
CREATE INDEX IF NOT EXISTS "{prefix}_notification_deliveries_capped" ON "{prefix}_notification_deliveries" (rule_cooldown, id)
    WHERE is_capped = 1;

-- The rule cooldowns not yet ended by a digest pass. created_pending counts the deliveries created Pending in it,
-- towards the cap.
CREATE TABLE IF NOT EXISTS "{prefix}_notification_rule_cooldowns" (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    rule TEXT NOT NULL,
    opened_at INTEGER NOT NULL,
    ends_at INTEGER NOT NULL,
    created_pending INTEGER NOT NULL
);

-- A rule's latest rule cooldown, the only one that can be open.
CREATE INDEX IF NOT EXISTS "{prefix}_notification_rule_cooldowns_by_rule" ON "{prefix}_notification_rule_cooldowns" (rule, id);

-- Every version of a rule that watches events: its name and event settings, compared exactly, and how far it has read.
-- events_id is its position among dead-letters, failed attempts or missed instants; starts_id among occurrences' jobs;
-- nodes_at and nodes_node among lost nodes by heartbeat, a null node meaning every node at nodes_at. PostgreSQL also
-- keeps a transaction id with each position; here the id alone is the position. A version is never removed.
CREATE TABLE IF NOT EXISTS "{prefix}_notification_rule_versions" (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    rule TEXT NOT NULL,
    "trigger" INTEGER NOT NULL,
    threshold REAL NOT NULL,
    tolerance_ticks INTEGER NOT NULL,
    started_at INTEGER NOT NULL,
    events_id INTEGER NOT NULL,
    starts_id INTEGER NOT NULL,
    nodes_at INTEGER NOT NULL,
    nodes_node TEXT NULL,
    UNIQUE (rule, "trigger", threshold, tolerance_ticks)
);

-- The events delivered for each rule name, whichever version delivered them, with the delivery created.
CREATE TABLE IF NOT EXISTS "{prefix}_notification_event_marks" (
    rule TEXT NOT NULL,
    event TEXT NOT NULL,
    delivery_id INTEGER NOT NULL,
    PRIMARY KEY (rule, event)
);

-- The failure rates' counts, kept by the lease holder as it reads the transitions after the last one it counted: one
-- row, created at the first evaluation of a failure rate, so rates count from then.
CREATE TABLE IF NOT EXISTS "{prefix}_notification_rate_progress" (
    singleton INTEGER PRIMARY KEY CHECK (singleton = 1),
    last_transition INTEGER NOT NULL
);

-- Each job name's ended and failed attempts since counting began, and the minute of its latest change.
CREATE TABLE IF NOT EXISTS "{prefix}_notification_rate_totals" (
    name TEXT PRIMARY KEY,
    attempts INTEGER NOT NULL,
    failures INTEGER NOT NULL,
    minute INTEGER NOT NULL
);

-- The same counts at the end of each minute a job name changed in; those older than 30 days are dropped but the
-- latest of them, which a window reaching that far back starts from.
CREATE TABLE IF NOT EXISTS "{prefix}_notification_rate_counts" (
    name TEXT NOT NULL,
    minute INTEGER NOT NULL,
    attempts INTEGER NOT NULL,
    failures INTEGER NOT NULL,
    PRIMARY KEY (name, minute)
);
