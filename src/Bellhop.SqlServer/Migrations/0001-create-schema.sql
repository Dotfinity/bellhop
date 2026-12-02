-- Every statement is idempotent, so applying this migration again leaves the schema unchanged. It is one batch, run in
-- one transaction; a script from BellhopSchema.GetScript sets the session options the filtered indexes need.
-- It creates the schema the PostgreSQL store reached in its sixteen migrations, in T-SQL:
-- * Enums are stored as their numeric value in int columns, and durations as .NET ticks in bigint columns.
-- * Times are datetime2(7) in UTC, written by SYSUTCDATETIME(): 100 ns, one .NET tick.
-- * Text a key or an index holds, and identifiers the core bounds, are nvarchar of the core's limit; any other text is
--   nvarchar(max). Identifiers use a binary collation, so they compare ordinally whatever the database's collation is.
-- * PostgreSQL's arrays are JSON arrays in nvarchar(max), and its jsonb is JSON text.
-- * PostgreSQL's partial indexes are filtered indexes. A filter cannot hold OR, so the claim's index of waiting jobs
--   with a throttle key is two indexes, one per key.
-- * PostgreSQL's inserting transaction id that orders alert events is an event_xact column: a rowversion value the
--   inserting transaction had used (see jobs).

IF NOT EXISTS (SELECT 1 FROM sys.schemas WHERE name = PARSENAME(N'{schema}', 1))
    EXEC (N'CREATE SCHEMA {schema}');

-- One row: the schema version and the store-wide maintenance pause.
IF OBJECT_ID(N'{schema}.store_state', N'U') IS NULL
    CREATE TABLE {schema}.store_state (
        singleton bit NOT NULL CONSTRAINT store_state_singleton_default DEFAULT 1
            CONSTRAINT store_state_pkey PRIMARY KEY CONSTRAINT store_state_singleton_check CHECK (singleton = 1),
        schema_version int NOT NULL,
        maintenance_on bit NOT NULL CONSTRAINT store_state_maintenance_on_default DEFAULT 0
    );

IF NOT EXISTS (SELECT 1 FROM {schema}.store_state)
    INSERT INTO {schema}.store_state (singleton, schema_version) VALUES (1, 0);

IF OBJECT_ID(N'{schema}.enqueue_order', N'SO') IS NULL
    CREATE SEQUENCE {schema}.enqueue_order AS bigint START WITH 1 INCREMENT BY 1;
IF OBJECT_ID(N'{schema}.lease_tokens', N'SO') IS NULL
    CREATE SEQUENCE {schema}.lease_tokens AS bigint START WITH 1 INCREMENT BY 1;
IF OBJECT_ID(N'{schema}.recurring_versions', N'SO') IS NULL
    CREATE SEQUENCE {schema}.recurring_versions AS bigint START WITH 1 INCREMENT BY 1;

-- retry_delay_ticks and tags are JSON arrays: of tick counts, and of the job's tags, each 'key' or 'key:value', distinct
-- and in the order they were first set. The secondary index holds an entry under 'tag' for each tag, and one under
-- 'correlationId' for the correlation id, written in the same statement as the job. cancel_requested is kept after the
-- job leaves processing. result is the serialized result of the last success, or null with result_size set when it was
-- dropped for being larger than ResultSizeLimit; result_size is its size in UTF-8 bytes. The progress columns hold the
-- latest progress the handler reported; log_size and log_truncated sum the job's captured log lines.
--
-- xact is the row's rowversion. It is read nowhere: it makes every transaction that writes a job use a rowversion
-- value, so MIN_ACTIVE_ROWVERSION() stays at or below it until that transaction ends. The alert events (a job's
-- transitions, an occurrence's start, a record of missed instants) are positioned by an event_xact column, a copy,
-- fixed at insert, of a rowversion value the inserting transaction had already used: a row whose event_xact is below
-- MIN_ACTIVE_ROWVERSION() was written by a committed transaction, and no row can appear below a position once every
-- transaction under it has ended. A rowversion itself moves on every update of its row, so it cannot be the position.
IF OBJECT_ID(N'{schema}.jobs', N'U') IS NULL
    CREATE TABLE {schema}.jobs (
        id bigint IDENTITY(1, 1) NOT NULL CONSTRAINT jobs_pkey PRIMARY KEY,
        name nvarchar(200) COLLATE Latin1_General_100_BIN2 NOT NULL,
        queue nvarchar(200) COLLATE Latin1_General_100_BIN2 NOT NULL,
        priority int NOT NULL,
        state int NOT NULL,
        payload nvarchar(max) NOT NULL,
        created_at datetime2(7) NOT NULL,
        scheduled_at datetime2(7) NULL,
        retry_at datetime2(7) NULL,
        enqueued_at datetime2(7) NULL,
        enqueue_order bigint NULL,
        attempt int NOT NULL CONSTRAINT jobs_attempt_default DEFAULT 0,
        max_attempts int NOT NULL,
        retry_delay_ticks nvarchar(max) NOT NULL,
        timeout_ticks bigint NOT NULL,
        lease_owner nvarchar(200) COLLATE Latin1_General_100_BIN2 NULL,
        lease_token nvarchar(64) COLLATE Latin1_General_100_BIN2 NULL,
        lease_expires_at datetime2(7) NULL,
        parent_id nvarchar(64) COLLATE Latin1_General_100_BIN2 NULL,
        trace_parent nvarchar(max) NULL,
        trace_state nvarchar(512) NULL,
        parameters nvarchar(max) NOT NULL CONSTRAINT jobs_parameters_default DEFAULT N'{}',
        cancel_requested bit NOT NULL CONSTRAINT jobs_cancel_requested_default DEFAULT 0,
        -- The job's unique key; null for a job without one. The recurring occurrence whose start created the job; null
        -- for a job created any other way.
        unique_key nvarchar(200) COLLATE Latin1_General_100_BIN2 NULL,
        occurrence_id bigint NULL,
        -- Which outcome of its parent (parent_id) releases a continuation, or of its batch (batch_id) a batch
        -- continuation, as ContinuationCondition's value; null for any other job.
        continuation_condition int NULL,
        -- The job's concurrency key and rate-limit key, null for none, and whether it counts against the claiming
        -- worker's LongRunning limit.
        concurrency_key nvarchar(200) COLLATE Latin1_General_100_BIN2 NULL,
        rate_limit_key nvarchar(200) COLLATE Latin1_General_100_BIN2 NULL,
        long_running bit NOT NULL CONSTRAINT jobs_long_running_default DEFAULT 0,
        result nvarchar(max) NULL,
        result_size bigint NULL,
        -- The batch a job is a member of (continuation_condition null) or, for a batch continuation, the batch it
        -- continues. No foreign key: a batch continuation keeps the id once its batch is removed.
        batch_id bigint NULL,
        tags nvarchar(max) NOT NULL CONSTRAINT jobs_tags_default DEFAULT N'[]',
        correlation_id nvarchar(128) COLLATE Latin1_General_100_BIN2 NULL,
        namespace nvarchar(32) COLLATE Latin1_General_100_BIN2 NOT NULL CONSTRAINT jobs_namespace_default DEFAULT N'default',
        progress float NULL,
        progress_message nvarchar(max) NULL,
        progress_attempt int NULL,
        progress_at datetime2(7) NULL,
        log_size bigint NOT NULL CONSTRAINT jobs_log_size_default DEFAULT 0,
        log_truncated bit NOT NULL CONSTRAINT jobs_log_truncated_default DEFAULT 0,
        xact rowversion NOT NULL
    );

-- Claims: a namespace's waiting jobs of a queue in claim order. It includes no other column on purpose: the pick's
-- lookup of each row in the table, with READPAST, is what passes over a job another transaction has locked by its id
-- alone (a cancel, a requeue), which an index covering the pick's filter would never read.
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'{schema}.jobs') AND name = N'jobs_enqueued_namespace')
    CREATE INDEX jobs_enqueued_namespace ON {schema}.jobs (queue, namespace, priority DESC, enqueue_order) WHERE state = 1;
-- Promotion: scheduled jobs by scheduledAt and failed jobs by retryAt.
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'{schema}.jobs') AND name = N'jobs_scheduled')
    CREATE INDEX jobs_scheduled ON {schema}.jobs (scheduled_at, id) WHERE state = 0;
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'{schema}.jobs') AND name = N'jobs_failed')
    CREATE INDEX jobs_failed ON {schema}.jobs (retry_at, id) WHERE state = 4;
-- Lease recovery and queue concurrency limits: the processing jobs.
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'{schema}.jobs') AND name = N'jobs_processing')
    CREATE INDEX jobs_processing ON {schema}.jobs (lease_expires_at, id) WHERE state = 2;
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'{schema}.jobs') AND name = N'jobs_processing_queue')
    CREATE INDEX jobs_processing_queue ON {schema}.jobs (queue) WHERE state = 2;
-- Unroutable marking and scheduling lag: the waiting jobs by when they entered Enqueued.
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'{schema}.jobs') AND name = N'jobs_enqueued_at')
    CREATE INDEX jobs_enqueued_at ON {schema}.jobs (enqueued_at, id) WHERE state = 1;
-- Returning unroutable jobs when a node with their handler arrives.
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'{schema}.jobs') AND name = N'jobs_unroutable')
    CREATE INDEX jobs_unroutable ON {schema}.jobs (name, id) WHERE state = 8;
-- At most one active job (Scheduled, Enqueued, Processing, Failed, Awaiting, Unroutable) of a namespace holds a unique
-- key. The index, not a read before the write, decides: of two writes that would make a second holder, the later one
-- fails on it, and the store recognises the lost race by the error's number and the statement that raised it.
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'{schema}.jobs') AND name = N'jobs_unique_key')
    CREATE UNIQUE INDEX jobs_unique_key ON {schema}.jobs (unique_key, namespace)
        WHERE unique_key IS NOT NULL AND state IN (0, 1, 2, 4, 7, 8);
-- The unfinished and Unroutable jobs of occurrences: the ones that can hold back or be superseded by a later occurrence.
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'{schema}.jobs') AND name = N'jobs_open_occurrence')
    CREATE INDEX jobs_open_occurrence ON {schema}.jobs (occurrence_id)
        WHERE occurrence_id IS NOT NULL AND state IN (0, 1, 2, 4, 7, 8);
-- The awaiting continuations of each parent, which the parent's outcome resolves in the same write: for a job with none,
-- that write is one probe of an index that holds only awaiting continuations.
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'{schema}.jobs') AND name = N'jobs_awaiting_continuations')
    CREATE INDEX jobs_awaiting_continuations ON {schema}.jobs (parent_id)
        WHERE state = 7 AND continuation_condition IS NOT NULL;
-- A claim counts the processing jobs of each concurrency key, and the processing LongRunning jobs of its node.
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'{schema}.jobs') AND name = N'jobs_processing_concurrency_key')
    CREATE INDEX jobs_processing_concurrency_key ON {schema}.jobs (concurrency_key)
        WHERE state = 2 AND concurrency_key IS NOT NULL;
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'{schema}.jobs') AND name = N'jobs_processing_long_running')
    CREATE INDEX jobs_processing_long_running ON {schema}.jobs (lease_owner)
        WHERE state = 2 AND long_running = 1;
-- A claim takes the limits lock while a job with a throttle key waits in its queues: one index per key, as a filter
-- cannot say "either key".
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'{schema}.jobs') AND name = N'jobs_enqueued_with_concurrency_key')
    CREATE INDEX jobs_enqueued_with_concurrency_key ON {schema}.jobs (queue, name)
        WHERE state = 1 AND concurrency_key IS NOT NULL;
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'{schema}.jobs') AND name = N'jobs_enqueued_with_rate_limit_key')
    CREATE INDEX jobs_enqueued_with_rate_limit_key ON {schema}.jobs (queue, name)
        WHERE state = 1 AND rate_limit_key IS NOT NULL;
-- A member's finish probes its batch's members by state, so a batch with many members costs it a few index pages.
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'{schema}.jobs') AND name = N'jobs_batch_members')
    CREATE INDEX jobs_batch_members ON {schema}.jobs (batch_id, state)
        WHERE batch_id IS NOT NULL AND continuation_condition IS NULL;
-- The awaiting batch continuations of each batch, which its move releases and its removal cancels.
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'{schema}.jobs') AND name = N'jobs_awaiting_batch_continuations')
    CREATE INDEX jobs_awaiting_batch_continuations ON {schema}.jobs (batch_id)
        WHERE state = 7 AND continuation_condition IN (3, 4);
-- The jobs waiting on each throttle key, by when they entered Enqueued.
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'{schema}.jobs') AND name = N'jobs_enqueued_concurrency_key')
    CREATE INDEX jobs_enqueued_concurrency_key ON {schema}.jobs (concurrency_key, enqueued_at)
        WHERE state = 1 AND concurrency_key IS NOT NULL;
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'{schema}.jobs') AND name = N'jobs_enqueued_rate_limit_key')
    CREATE INDEX jobs_enqueued_rate_limit_key ON {schema}.jobs (rate_limit_key, enqueued_at)
        WHERE state = 1 AND rate_limit_key IS NOT NULL;

-- lease_token is the token of the claim a Claimed transition records, so an attempt can be found by its claim; detachment,
-- on a Claimed transition, why that attempt's handler kept running without its claim (AttemptDetachment). attempt is the
-- job's attempt number on a transition that ended a failed attempt, and null on every other. event_xact positions the
-- transition among the alert events (see jobs): @@DBTS, the database's last rowversion, when the row is inserted. Every
-- transition is inserted after the write of its job, in that write's transaction, so the value is at or above the
-- rowversion that write used.
IF OBJECT_ID(N'{schema}.job_transitions', N'U') IS NULL
    CREATE TABLE {schema}.job_transitions (
        id bigint IDENTITY(1, 1) NOT NULL CONSTRAINT job_transitions_pkey PRIMARY KEY,
        job_id bigint NOT NULL CONSTRAINT job_transitions_job_id_fkey REFERENCES {schema}.jobs (id) ON DELETE CASCADE,
        from_state int NULL,
        to_state int NOT NULL,
        at datetime2(7) NOT NULL,
        node nvarchar(200) COLLATE Latin1_General_100_BIN2 NOT NULL,
        reason int NOT NULL,
        exception_type nvarchar(max) NULL,
        message nvarchar(max) NULL,
        stack_trace nvarchar(max) NULL,
        lease_token nvarchar(64) COLLATE Latin1_General_100_BIN2 NULL,
        detachment int NULL,
        event_xact bigint NOT NULL CONSTRAINT job_transitions_event_xact_default DEFAULT CAST(@@DBTS AS bigint),
        attempt int NULL
    );

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'{schema}.job_transitions') AND name = N'job_transitions_job')
    CREATE INDEX job_transitions_job ON {schema}.job_transitions (job_id, id);
-- The events rules watch, in the order evaluations read them: dead-letters, and failed attempts by attempt number.
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'{schema}.job_transitions') AND name = N'job_transitions_dead_lettered')
    CREATE INDEX job_transitions_dead_lettered ON {schema}.job_transitions (event_xact, id) WHERE to_state = 5;
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'{schema}.job_transitions') AND name = N'job_transitions_failed_attempts')
    CREATE INDEX job_transitions_failed_attempts ON {schema}.job_transitions (attempt, event_xact, id)
        WHERE reason IN (6, 7, 8, 9, 11, 16);

-- The secondary index. An entry is not tied to a job record, so job_id is the id as text, with no foreign key. SQL
-- Server compares text ignoring trailing spaces, in keys too, so the byte lengths of the index name and the value are
-- part of the key: "vip" and "vip " are entries of their own.
IF OBJECT_ID(N'{schema}.job_index', N'U') IS NULL
    CREATE TABLE {schema}.job_index (
        index_name nvarchar(64) COLLATE Latin1_General_100_BIN2 NOT NULL,
        value nvarchar(256) COLLATE Latin1_General_100_BIN2 NOT NULL,
        job_id nvarchar(64) COLLATE Latin1_General_100_BIN2 NOT NULL,
        namespace nvarchar(32) COLLATE Latin1_General_100_BIN2 NOT NULL CONSTRAINT job_index_namespace_default DEFAULT N'default',
        index_name_bytes AS DATALENGTH(index_name) PERSISTED NOT NULL,
        value_bytes AS DATALENGTH(value) PERSISTED NOT NULL,
        CONSTRAINT job_index_pkey PRIMARY KEY (index_name, index_name_bytes, value, value_bytes, job_id)
    );

-- A job's index entries by its id, which deleting a job, retention and the removal of batches delete them by; the
-- primary key starts with index_name, so without this each of those deletes scans the whole table.
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'{schema}.job_index') AND name = N'job_index_job')
    CREATE INDEX job_index_job ON {schema}.job_index (job_id);

-- A job's captured log lines, from every attempt, numbered from 1 in the order they were written. A line's
-- properties are JSON arrays of its keys and values at the same positions; a value may be null. The size is the line's
-- as the node counted it against the job's limit.
IF OBJECT_ID(N'{schema}.job_log_lines', N'U') IS NULL
    CREATE TABLE {schema}.job_log_lines (
        job_id bigint NOT NULL CONSTRAINT job_log_lines_job_id_fkey REFERENCES {schema}.jobs (id) ON DELETE CASCADE,
        line_no int NOT NULL,
        attempt int NOT NULL,
        logged_at datetime2(7) NOT NULL,
        level smallint NOT NULL,
        category nvarchar(max) NOT NULL,
        message nvarchar(max) NOT NULL,
        property_keys nvarchar(max) NOT NULL,
        property_values nvarchar(max) NOT NULL,
        exception nvarchar(max) NULL,
        size bigint NOT NULL,
        CONSTRAINT job_log_lines_pkey PRIMARY KEY (job_id, line_no)
    );

-- Only the queues that are paused or have a concurrency limit.
IF OBJECT_ID(N'{schema}.queues', N'U') IS NULL
    CREATE TABLE {schema}.queues (
        name nvarchar(200) COLLATE Latin1_General_100_BIN2 NOT NULL CONSTRAINT queues_pkey PRIMARY KEY,
        is_paused bit NOT NULL,
        concurrency_limit int NULL
    );

-- The operators' settings of each throttle key: a concurrency key's Max (1 when null) and a rate-limit key's limit,
-- its window in .NET ticks and whether the window slides. A key has a row only while something is set.
IF OBJECT_ID(N'{schema}.throttles', N'U') IS NULL
    CREATE TABLE {schema}.throttles (
        [key] nvarchar(200) COLLATE Latin1_General_100_BIN2 NOT NULL CONSTRAINT throttles_pkey PRIMARY KEY,
        concurrency_key_max int NULL CONSTRAINT throttles_concurrency_key_max_check CHECK (concurrency_key_max >= 1),
        rate_limit int NULL CONSTRAINT throttles_rate_limit_check CHECK (rate_limit >= 1),
        window_ticks bigint NULL CONSTRAINT throttles_window_ticks_check
            CHECK (window_ticks >= 10000 AND window_ticks % 10000 = 0 AND window_ticks <= 25920000000000),
        sliding bit NULL,
        CONSTRAINT throttles_rate_limit_parts_check CHECK (
            (rate_limit IS NULL AND window_ticks IS NULL AND sliding IS NULL)
            OR (rate_limit IS NOT NULL AND window_ticks IS NOT NULL AND sliding IS NOT NULL)),
        CONSTRAINT throttles_setting_check CHECK (concurrency_key_max IS NOT NULL OR rate_limit IS NOT NULL)
    );

-- The recorded starts of each rate-limited key: only its latest rate_limit of them are kept, and none once the key's
-- rate limit is removed.
IF OBJECT_ID(N'{schema}.throttle_starts', N'U') IS NULL
    CREATE TABLE {schema}.throttle_starts (
        id bigint IDENTITY(1, 1) NOT NULL CONSTRAINT throttle_starts_pkey PRIMARY KEY,
        [key] nvarchar(200) COLLATE Latin1_General_100_BIN2 NOT NULL,
        started_at datetime2(7) NOT NULL
    );

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'{schema}.throttle_starts') AND name = N'throttle_starts_key')
    CREATE INDEX throttle_starts_key ON {schema}.throttle_starts ([key], started_at, id);

-- names and recurring_jobs are JSON: the node's job names, and its recurring jobs. namespace has no default: a node
-- that records none is not one of this release. stopped_at is when the node recorded that it stopped cleanly, after its
-- latest heartbeat; a heartbeat sets it back to null.
IF OBJECT_ID(N'{schema}.nodes', N'U') IS NULL
    CREATE TABLE {schema}.nodes (
        node nvarchar(200) COLLATE Latin1_General_100_BIN2 NOT NULL CONSTRAINT nodes_pkey PRIMARY KEY,
        names nvarchar(max) NOT NULL,
        recurring_jobs nvarchar(max) NOT NULL,
        last_heartbeat_at datetime2(7) NOT NULL,
        namespace nvarchar(32) COLLATE Latin1_General_100_BIN2 NULL,
        stopped_at datetime2(7) NULL
    );

-- Lost nodes by their latest heartbeat.
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'{schema}.nodes') AND name = N'nodes_heartbeat')
    CREATE INDEX nodes_heartbeat ON {schema}.nodes (last_heartbeat_at, node);

-- A batch: its name, a label; its state, as BatchState's value; and how many members it was created with.
IF OBJECT_ID(N'{schema}.batches', N'U') IS NULL
    CREATE TABLE {schema}.batches (
        id bigint IDENTITY(1, 1) NOT NULL CONSTRAINT batches_pkey PRIMARY KEY,
        name nvarchar(200) COLLATE Latin1_General_100_BIN2 NOT NULL,
        state int NOT NULL,
        member_count int NOT NULL,
        created_at datetime2(7) NOT NULL,
        namespace nvarchar(32) COLLATE Latin1_General_100_BIN2 NOT NULL CONSTRAINT batches_namespace_default DEFAULT N'default'
    );

-- The batches that removal can take: every one that is no longer open.
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'{schema}.batches') AND name = N'batches_finished')
    CREATE INDEX batches_finished ON {schema}.batches (id) WHERE state <> 0;

-- A recurring job's validity window, active_from and active_until, is the first and last instants of its schedule it
-- is triggered for; null for no bound.
IF OBJECT_ID(N'{schema}.recurring_jobs', N'U') IS NULL
    CREATE TABLE {schema}.recurring_jobs (
        name nvarchar(200) COLLATE Latin1_General_100_BIN2 NOT NULL CONSTRAINT recurring_jobs_pkey PRIMARY KEY,
        origin int NOT NULL,
        state int NOT NULL,
        state_before_orphan int NULL,
        job_name nvarchar(200) COLLATE Latin1_General_100_BIN2 NOT NULL,
        schedule nvarchar(max) NOT NULL,
        time_mode int NOT NULL,
        time_zone nvarchar(max) NULL,
        misfire_policy int NOT NULL,
        overlap_policy int NOT NULL,
        orphan_policy int NOT NULL,
        allow_runtime_override bit NOT NULL,
        payload nvarchar(max) NULL,
        definition_hash nvarchar(200) COLLATE Latin1_General_100_BIN2 NULL,
        next_run_at datetime2(7) NULL,
        version bigint NOT NULL,
        max_queued_occurrences int NOT NULL CONSTRAINT recurring_jobs_max_queued_occurrences_default DEFAULT 1,
        max_run_all_occurrences int NOT NULL CONSTRAINT recurring_jobs_max_run_all_occurrences_default DEFAULT 1,
        active_from datetime2(7) NULL,
        active_until datetime2(7) NULL,
        namespace nvarchar(32) COLLATE Latin1_General_100_BIN2 NOT NULL CONSTRAINT recurring_jobs_namespace_default DEFAULT N'default'
    );

-- Triggers find the active recurring jobs that are due by NextRunAt.
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'{schema}.recurring_jobs') AND name = N'recurring_jobs_next_run')
    CREATE INDEX recurring_jobs_next_run ON {schema}.recurring_jobs (next_run_at, name) WHERE state = 0;

-- Every occurrence of a recurring job, kept by name after the job is removed. A waiting occurrence keeps the job it
-- enqueues when it starts, its throttles, tags (a JSON array), correlation id and parameters included; those columns
-- are null once it started or was skipped. start_xact positions a started occurrence's start among the alert events
-- (see jobs): @@DBTS taken after its job was inserted, in the same transaction, so at or above that job's rowversion;
-- null until it starts.
IF OBJECT_ID(N'{schema}.recurring_occurrences', N'U') IS NULL
    CREATE TABLE {schema}.recurring_occurrences (
        id bigint IDENTITY(1, 1) NOT NULL CONSTRAINT recurring_occurrences_pkey PRIMARY KEY,
        name nvarchar(200) COLLATE Latin1_General_100_BIN2 NOT NULL,
        state int NOT NULL,
        skip_reason int NULL,
        scheduled_for datetime2(7) NOT NULL,
        job_id bigint NULL,
        job_name nvarchar(200) COLLATE Latin1_General_100_BIN2 NULL,
        payload nvarchar(max) NULL,
        queue nvarchar(200) COLLATE Latin1_General_100_BIN2 NULL,
        priority int NULL,
        max_attempts int NULL,
        retry_delay_ticks nvarchar(max) NULL,
        timeout_ticks bigint NULL,
        parent_id nvarchar(64) COLLATE Latin1_General_100_BIN2 NULL,
        trace_parent nvarchar(max) NULL,
        trace_state nvarchar(512) NULL,
        concurrency_key nvarchar(200) COLLATE Latin1_General_100_BIN2 NULL,
        rate_limit_key nvarchar(200) COLLATE Latin1_General_100_BIN2 NULL,
        long_running bit NULL,
        tags nvarchar(max) NULL,
        correlation_id nvarchar(128) COLLATE Latin1_General_100_BIN2 NULL,
        parameters nvarchar(max) NULL,
        namespace nvarchar(32) COLLATE Latin1_General_100_BIN2 NOT NULL CONSTRAINT recurring_occurrences_namespace_default DEFAULT N'default',
        start_xact bigint NULL
    );

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'{schema}.recurring_occurrences') AND name = N'recurring_occurrences_name')
    CREATE INDEX recurring_occurrences_name ON {schema}.recurring_occurrences (name, id);
-- Starting waiting occurrences finds the names that have one. The namespace is included, so that read looks up no row:
-- with READ_COMMITTED_SNAPSHOT off, a lookup waits for a row being written while holding this index's key, and
-- deadlocks with a writer that then needs the key.
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'{schema}.recurring_occurrences') AND name = N'recurring_occurrences_waiting')
    CREATE INDEX recurring_occurrences_waiting ON {schema}.recurring_occurrences (name, id) INCLUDE (namespace) WHERE state = 0;
-- The starts alert rules watch, in the order evaluations read them.
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'{schema}.recurring_occurrences') AND name = N'recurring_occurrences_starts')
    CREATE INDEX recurring_occurrences_starts ON {schema}.recurring_occurrences (start_xact, id) WHERE start_xact IS NOT NULL;

-- The outcome last recorded for each recurring job name.
IF OBJECT_ID(N'{schema}.recurring_outcomes', N'U') IS NULL
    CREATE TABLE {schema}.recurring_outcomes (
        name nvarchar(200) COLLATE Latin1_General_100_BIN2 NOT NULL CONSTRAINT recurring_outcomes_pkey PRIMARY KEY,
        kind int NOT NULL,
        occurrence_id bigint NOT NULL,
        scheduled_for datetime2(7) NOT NULL,
        job_id bigint NULL,
        skip_reason int NULL,
        at datetime2(7) NOT NULL,
        namespace nvarchar(32) COLLATE Latin1_General_100_BIN2 NOT NULL CONSTRAINT recurring_outcomes_namespace_default DEFAULT N'default'
    );

-- The records of missed instants. The occurrences a write created for them are kept as they were decided, one element
-- per occurrence in each JSON array. xact is the row's rowversion, and event_xact positions the record among the alert
-- events (see jobs): the record's own first rowversion, copied by the statement after its insert, in the same
-- transaction; a committed record always has it.
IF OBJECT_ID(N'{schema}.recurring_misses', N'U') IS NULL
    CREATE TABLE {schema}.recurring_misses (
        id bigint IDENTITY(1, 1) NOT NULL CONSTRAINT recurring_misses_pkey PRIMARY KEY,
        name nvarchar(200) COLLATE Latin1_General_100_BIN2 NOT NULL,
        first_missed datetime2(7) NOT NULL,
        last_missed datetime2(7) NOT NULL,
        missed_count bigint NOT NULL,
        dropped_count bigint NOT NULL,
        dropped_by int NULL,
        recorded_at datetime2(7) NOT NULL,
        occurrence_ids nvarchar(max) NOT NULL,
        occurrence_states nvarchar(max) NOT NULL,
        occurrence_skip_reasons nvarchar(max) NOT NULL,
        occurrence_scheduled_for nvarchar(max) NOT NULL,
        occurrence_job_ids nvarchar(max) NOT NULL,
        namespace nvarchar(32) COLLATE Latin1_General_100_BIN2 NOT NULL CONSTRAINT recurring_misses_namespace_default DEFAULT N'default',
        xact rowversion NOT NULL,
        event_xact bigint NULL
    );

-- Retention removes the oldest records first.
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'{schema}.recurring_misses') AND name = N'recurring_misses_recorded')
    CREATE INDEX recurring_misses_recorded ON {schema}.recurring_misses (recorded_at, id);
-- The missed instants rules watch, in the order evaluations read them.
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'{schema}.recurring_misses') AND name = N'recurring_misses_events')
    CREATE INDEX recurring_misses_events ON {schema}.recurring_misses (event_xact, id) WHERE event_xact IS NOT NULL;

-- The notification lease: at most one row. It is held up to and including expires_at; its token comes from the
-- lease_tokens sequence that job leases use, so no token is ever issued twice. A released lease has no row.
IF OBJECT_ID(N'{schema}.notification_lease', N'U') IS NULL
    CREATE TABLE {schema}.notification_lease (
        id smallint NOT NULL CONSTRAINT notification_lease_pkey PRIMARY KEY CONSTRAINT notification_lease_id_check CHECK (id = 1),
        token nvarchar(64) COLLATE Latin1_General_100_BIN2 NOT NULL,
        node nvarchar(200) COLLATE Latin1_General_100_BIN2 NOT NULL,
        expires_at datetime2(7) NOT NULL
    );

-- Who published the notification rules below, and when: at most one row, absent until rules are first published.
IF OBJECT_ID(N'{schema}.notification_rule_set', N'U') IS NULL
    CREATE TABLE {schema}.notification_rule_set (
        id smallint NOT NULL CONSTRAINT notification_rule_set_pkey PRIMARY KEY CONSTRAINT notification_rule_set_id_check CHECK (id = 1),
        node nvarchar(200) COLLATE Latin1_General_100_BIN2 NOT NULL,
        published_at datetime2(7) NOT NULL
    );

-- The notification rules the lease holder last published; durations in .NET ticks, so they are kept exactly.
IF OBJECT_ID(N'{schema}.notification_rules', N'U') IS NULL
    CREATE TABLE {schema}.notification_rules (
        name nvarchar(200) COLLATE Latin1_General_100_BIN2 NOT NULL CONSTRAINT notification_rules_pkey PRIMARY KEY,
        [trigger] int NOT NULL,
        channel nvarchar(200) COLLATE Latin1_General_100_BIN2 NOT NULL,
        threshold float NULL,
        window_ticks bigint NULL,
        tolerance_ticks bigint NULL,
        template nvarchar(max) NULL,
        cooldown_ticks bigint NOT NULL,
        origin int NOT NULL,
        overrides_configuration bit NOT NULL
    );

-- Every notification delivery, by id in creation order; node is the lease holder that last wrote it. next_attempt_at
-- is when a pending delivery is next due, by the database's clock: when it was created, then when its last write said.
-- last_error is why its last failed attempt failed, naming at most the channel's host.
--
-- cooldown_ends_at ends the subject cooldown that a delivery created Pending by a rule's firing opened: created_at plus
-- the rule's cooldown, and null for every other delivery. The cooldown is open while the delivery is pending, or sent
-- and this is later than now; a failed delivery closes it. rule_cooldown is the rule cooldown a delivery was created in,
-- with no foreign key: a rule cooldown's row goes once it has ended. is_capped says the rule's cap, not a subject
-- cooldown, suppressed it. The digest columns say what a digest holds, digest_subjects as a JSON array.
--
-- subject_hash keys the subject cooldowns' index: a rule and a subject of 500 characters each pass the 1700 bytes an
-- index key holds, so the index keys the subject's SHA-256 instead, and a lookup compares the subject itself too.
IF OBJECT_ID(N'{schema}.notification_deliveries', N'U') IS NULL
    CREATE TABLE {schema}.notification_deliveries (
        id bigint IDENTITY(1, 1) NOT NULL CONSTRAINT notification_deliveries_pkey PRIMARY KEY,
        [rule] nvarchar(500) COLLATE Latin1_General_100_BIN2 NOT NULL,
        subject nvarchar(500) COLLATE Latin1_General_100_BIN2 NOT NULL,
        state int NOT NULL,
        is_test bit NOT NULL,
        is_digest bit NOT NULL,
        attempts int NOT NULL,
        created_at datetime2(7) NOT NULL,
        updated_at datetime2(7) NOT NULL,
        node nvarchar(200) COLLATE Latin1_General_100_BIN2 NOT NULL,
        next_attempt_at datetime2(7) NOT NULL CONSTRAINT notification_deliveries_next_attempt_at_default DEFAULT SYSUTCDATETIME(),
        last_error nvarchar(max) NULL,
        cooldown_ends_at datetime2(7) NULL,
        rule_cooldown bigint NULL,
        is_capped bit NOT NULL CONSTRAINT notification_deliveries_is_capped_default DEFAULT 0,
        digest_deliveries int NULL,
        digest_subject_count int NULL,
        digest_subjects nvarchar(max) NULL,
        subject_hash AS CAST(HASHBYTES('SHA2_256', subject) AS binary(32)) PERSISTED
    );

-- The pending (state 0) deliveries in the order the sender reads the due ones: earliest due first, then by id.
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'{schema}.notification_deliveries') AND name = N'notification_deliveries_due')
    CREATE INDEX notification_deliveries_due ON {schema}.notification_deliveries (next_attempt_at, id) WHERE state = 0;
-- The latest deliveries of one state, newest first; the latest of every state are read by the primary key.
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'{schema}.notification_deliveries') AND name = N'notification_deliveries_by_state')
    CREATE INDEX notification_deliveries_by_state ON {schema}.notification_deliveries (state, id);
-- The latest subject cooldown of a rule and subject, the only one that can be open.
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'{schema}.notification_deliveries') AND name = N'notification_deliveries_subject_cooldowns')
    CREATE INDEX notification_deliveries_subject_cooldowns ON {schema}.notification_deliveries ([rule], subject_hash, id)
        WHERE cooldown_ends_at IS NOT NULL;
-- The deliveries the cap suppressed in a rule cooldown, for its digest.
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'{schema}.notification_deliveries') AND name = N'notification_deliveries_capped')
    CREATE INDEX notification_deliveries_capped ON {schema}.notification_deliveries (rule_cooldown, id) WHERE is_capped = 1;

-- The rule cooldowns not yet ended by a digest pass: at most one open per rule, while ends_at is later than now or a
-- delivery created Pending in it is still pending. created_pending counts those deliveries, towards the cap.
IF OBJECT_ID(N'{schema}.notification_rule_cooldowns', N'U') IS NULL
    CREATE TABLE {schema}.notification_rule_cooldowns (
        id bigint IDENTITY(1, 1) NOT NULL CONSTRAINT notification_rule_cooldowns_pkey PRIMARY KEY,
        [rule] nvarchar(500) COLLATE Latin1_General_100_BIN2 NOT NULL,
        opened_at datetime2(7) NOT NULL,
        ends_at datetime2(7) NOT NULL,
        created_pending int NOT NULL
    );

-- A rule's latest rule cooldown, the only one that can be open.
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'{schema}.notification_rule_cooldowns') AND name = N'notification_rule_cooldowns_by_rule')
    CREATE INDEX notification_rule_cooldowns_by_rule ON {schema}.notification_rule_cooldowns ([rule], id);

-- Every version of a rule that watches events: its name and event settings, compared exactly, and how far it has read.
-- events_xact and events_id are its position among dead-letters, failed attempts or missed instants; starts_xact and
-- starts_id among occurrences' starts, each xact an event_xact (see jobs); nodes_at and nodes_node among lost nodes by
-- heartbeat, a null node meaning every node at nodes_at. A version is never removed, so one that comes back continues
-- where it stopped.
IF OBJECT_ID(N'{schema}.notification_rule_versions', N'U') IS NULL
    CREATE TABLE {schema}.notification_rule_versions (
        id bigint IDENTITY(1, 1) NOT NULL CONSTRAINT notification_rule_versions_pkey PRIMARY KEY,
        [rule] nvarchar(200) COLLATE Latin1_General_100_BIN2 NOT NULL,
        [trigger] int NOT NULL,
        threshold float NOT NULL,
        tolerance_ticks bigint NOT NULL,
        started_at datetime2(7) NOT NULL,
        events_xact bigint NOT NULL,
        events_id bigint NOT NULL,
        starts_xact bigint NOT NULL,
        starts_id bigint NOT NULL,
        nodes_at datetime2(7) NOT NULL,
        nodes_node nvarchar(200) COLLATE Latin1_General_100_BIN2 NULL,
        CONSTRAINT notification_rule_versions_rule_trigger_threshold_tolerance_ticks_key UNIQUE ([rule], [trigger], threshold, tolerance_ticks)
    );

-- The events delivered for each rule name, whichever version delivered them, with the delivery created.
IF OBJECT_ID(N'{schema}.notification_event_marks', N'U') IS NULL
    CREATE TABLE {schema}.notification_event_marks (
        [rule] nvarchar(200) COLLATE Latin1_General_100_BIN2 NOT NULL,
        event nvarchar(250) COLLATE Latin1_General_100_BIN2 NOT NULL,
        delivery_id bigint NOT NULL,
        CONSTRAINT notification_event_marks_pkey PRIMARY KEY ([rule], event)
    );

-- The failure rates' counts, kept by the lease holder as it reads the transitions after the last one it counted: one
-- row, created at the first evaluation of a failure rate, so rates count from then.
IF OBJECT_ID(N'{schema}.notification_rate_progress', N'U') IS NULL
    CREATE TABLE {schema}.notification_rate_progress (
        singleton bit NOT NULL CONSTRAINT notification_rate_progress_singleton_default DEFAULT 1
            CONSTRAINT notification_rate_progress_pkey PRIMARY KEY
            CONSTRAINT notification_rate_progress_singleton_check CHECK (singleton = 1),
        last_transition bigint NOT NULL
    );

-- Each job name's ended and failed attempts since counting began, and the minute of its latest change.
IF OBJECT_ID(N'{schema}.notification_rate_totals', N'U') IS NULL
    CREATE TABLE {schema}.notification_rate_totals (
        name nvarchar(200) COLLATE Latin1_General_100_BIN2 NOT NULL CONSTRAINT notification_rate_totals_pkey PRIMARY KEY,
        attempts bigint NOT NULL,
        failures bigint NOT NULL,
        minute datetime2(7) NOT NULL
    );

-- The same counts at the end of each minute a job name changed in; those older than 30 days are dropped but the
-- latest of them, which a window reaching that far back starts from.
IF OBJECT_ID(N'{schema}.notification_rate_counts', N'U') IS NULL
    CREATE TABLE {schema}.notification_rate_counts (
        name nvarchar(200) COLLATE Latin1_General_100_BIN2 NOT NULL,
        minute datetime2(7) NOT NULL,
        attempts bigint NOT NULL,
        failures bigint NOT NULL,
        CONSTRAINT notification_rate_counts_pkey PRIMARY KEY (name, minute)
    );
