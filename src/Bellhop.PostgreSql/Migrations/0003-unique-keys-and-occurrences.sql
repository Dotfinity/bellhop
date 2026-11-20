-- Every statement is idempotent, so applying this migration again leaves the schema unchanged.
-- Nodes of the release before never write the new columns, so the unique index below holds no entry of theirs.

-- The job's unique key, compared ordinally; null for a job without one.
ALTER TABLE {schema}.jobs ADD COLUMN IF NOT EXISTS unique_key text COLLATE "C" NULL;

-- The recurring occurrence whose start created the job; null for a job created any other way.
ALTER TABLE {schema}.jobs ADD COLUMN IF NOT EXISTS occurrence_id bigint NULL;

-- At most one active job (Scheduled, Enqueued, Processing, Failed, Awaiting, Unroutable) holds a unique key. The index,
-- not a read before the write, decides: of two writes that would make a second holder, the later one conflicts.
CREATE UNIQUE INDEX IF NOT EXISTS jobs_unique_key ON {schema}.jobs (unique_key)
    WHERE unique_key IS NOT NULL AND state IN (0, 1, 2, 4, 7, 8);

-- The unfinished and Unroutable jobs of occurrences: the ones that can hold back or be superseded by a later occurrence.
CREATE INDEX IF NOT EXISTS jobs_open_occurrence ON {schema}.jobs (occurrence_id)
    WHERE occurrence_id IS NOT NULL AND state IN (0, 1, 2, 4, 7, 8);

ALTER TABLE {schema}.recurring_jobs ADD COLUMN IF NOT EXISTS max_queued_occurrences integer NOT NULL DEFAULT 1;
ALTER TABLE {schema}.recurring_jobs ADD COLUMN IF NOT EXISTS max_run_all_occurrences integer NOT NULL DEFAULT 1;

-- Every occurrence of a recurring job, kept by name after the job is removed. A waiting occurrence keeps the job it
-- enqueues when it starts; those columns are null once it started or was skipped.
CREATE TABLE IF NOT EXISTS {schema}.recurring_occurrences (
    id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    name text COLLATE "C" NOT NULL,
    state integer NOT NULL,
    skip_reason integer NULL,
    scheduled_for timestamptz NOT NULL,
    job_id bigint NULL,
    job_name text NULL,
    payload text NULL,
    queue text NULL,
    priority integer NULL,
    max_attempts integer NULL,
    retry_delay_ticks bigint[] NULL,
    timeout_ticks bigint NULL,
    parent_id text NULL,
    trace_parent text NULL,
    trace_state text NULL
);

CREATE INDEX IF NOT EXISTS recurring_occurrences_name ON {schema}.recurring_occurrences (name, id);
-- Starting waiting occurrences finds the names that have one.
CREATE INDEX IF NOT EXISTS recurring_occurrences_waiting ON {schema}.recurring_occurrences (name, id) WHERE state = 0;

-- The outcome last recorded for each recurring job name.
CREATE TABLE IF NOT EXISTS {schema}.recurring_outcomes (
    name text COLLATE "C" PRIMARY KEY,
    kind integer NOT NULL,
    occurrence_id bigint NOT NULL,
    scheduled_for timestamptz NOT NULL,
    job_id bigint NULL,
    skip_reason integer NULL,
    at timestamptz NOT NULL
);

-- The records of missed instants. The occurrences a write created for them are kept as they were decided, one array
-- element per occurrence.
CREATE TABLE IF NOT EXISTS {schema}.recurring_misses (
    id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    name text COLLATE "C" NOT NULL,
    first_missed timestamptz NOT NULL,
    last_missed timestamptz NOT NULL,
    missed_count bigint NOT NULL,
    dropped_count bigint NOT NULL,
    dropped_by integer NULL,
    recorded_at timestamptz NOT NULL,
    occurrence_ids bigint[] NOT NULL,
    occurrence_states integer[] NOT NULL,
    occurrence_skip_reasons integer[] NOT NULL,
    occurrence_scheduled_for timestamptz[] NOT NULL,
    occurrence_job_ids bigint[] NOT NULL
);

-- Retention removes the oldest records first.
CREATE INDEX IF NOT EXISTS recurring_misses_recorded ON {schema}.recurring_misses (recorded_at, id);
