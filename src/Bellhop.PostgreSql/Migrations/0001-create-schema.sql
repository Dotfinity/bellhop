-- Every statement is idempotent, so applying this migration again leaves the schema unchanged.
-- Enums are stored as their numeric value in integer columns, and durations as .NET ticks in bigint columns.

-- CREATE SCHEMA checks the CREATE privilege on the database before IF NOT EXISTS, so it runs only when the schema is
-- missing: a role that owns a schema a DBA created for it migrates without that privilege.
DO $create_schema$
BEGIN
    IF pg_catalog.to_regnamespace('{schema}') IS NULL THEN
        CREATE SCHEMA IF NOT EXISTS {schema};
    END IF;
END
$create_schema$;

-- One row: the schema version and the store-wide maintenance pause.
CREATE TABLE IF NOT EXISTS {schema}.store_state (
    singleton boolean PRIMARY KEY DEFAULT true CHECK (singleton),
    schema_version integer NOT NULL,
    maintenance_on boolean NOT NULL DEFAULT false
);

INSERT INTO {schema}.store_state (singleton, schema_version) VALUES (true, 0) ON CONFLICT DO NOTHING;

CREATE SEQUENCE IF NOT EXISTS {schema}.enqueue_order;
CREATE SEQUENCE IF NOT EXISTS {schema}.lease_tokens;
CREATE SEQUENCE IF NOT EXISTS {schema}.recurring_versions;

CREATE TABLE IF NOT EXISTS {schema}.jobs (
    id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    name text COLLATE "C" NOT NULL,
    queue text COLLATE "C" NOT NULL,
    priority integer NOT NULL,
    state integer NOT NULL,
    payload text NOT NULL,
    created_at timestamptz NOT NULL,
    scheduled_at timestamptz NULL,
    retry_at timestamptz NULL,
    enqueued_at timestamptz NULL,
    enqueue_order bigint NULL,
    attempt integer NOT NULL DEFAULT 0,
    max_attempts integer NOT NULL,
    retry_delay_ticks bigint[] NOT NULL,
    timeout_ticks bigint NOT NULL,
    lease_owner text NULL,
    lease_token text COLLATE "C" NULL,
    lease_expires_at timestamptz NULL,
    parent_id text NULL,
    trace_parent text NULL,
    trace_state text NULL,
    parameters jsonb NOT NULL DEFAULT '{}'
);

-- Claims: the waiting jobs of a queue in claim order.
CREATE INDEX IF NOT EXISTS jobs_enqueued ON {schema}.jobs (queue, priority DESC, enqueue_order) WHERE state = 1;
-- Promotion: scheduled jobs by scheduledAt and failed jobs by retryAt.
CREATE INDEX IF NOT EXISTS jobs_scheduled ON {schema}.jobs (scheduled_at, id) WHERE state = 0;
CREATE INDEX IF NOT EXISTS jobs_failed ON {schema}.jobs (retry_at, id) WHERE state = 4;
-- Lease recovery and queue concurrency limits: the processing jobs.
CREATE INDEX IF NOT EXISTS jobs_processing ON {schema}.jobs (lease_expires_at, id) WHERE state = 2;
CREATE INDEX IF NOT EXISTS jobs_processing_queue ON {schema}.jobs (queue) WHERE state = 2;
-- Unroutable marking and scheduling lag: the waiting jobs by when they entered Enqueued.
CREATE INDEX IF NOT EXISTS jobs_enqueued_at ON {schema}.jobs (enqueued_at, id) WHERE state = 1;
-- Returning unroutable jobs when a node with their handler arrives.
CREATE INDEX IF NOT EXISTS jobs_unroutable ON {schema}.jobs (name, id) WHERE state = 8;

CREATE TABLE IF NOT EXISTS {schema}.job_transitions (
    id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    job_id bigint NOT NULL REFERENCES {schema}.jobs (id) ON DELETE CASCADE,
    from_state integer NULL,
    to_state integer NOT NULL,
    at timestamptz NOT NULL,
    node text NOT NULL,
    reason integer NOT NULL,
    exception_type text NULL,
    message text NULL,
    stack_trace text NULL
);

CREATE INDEX IF NOT EXISTS job_transitions_job ON {schema}.job_transitions (job_id, id);

-- The secondary index. An entry is not tied to a job record, so job_id is the id as text, with no foreign key.
CREATE TABLE IF NOT EXISTS {schema}.job_index (
    index_name text COLLATE "C" NOT NULL,
    value text COLLATE "C" NOT NULL,
    job_id text COLLATE "C" NOT NULL,
    PRIMARY KEY (index_name, value, job_id)
);

-- Only the queues that are paused or have a concurrency limit.
CREATE TABLE IF NOT EXISTS {schema}.queues (
    name text COLLATE "C" PRIMARY KEY,
    is_paused boolean NOT NULL,
    concurrency_limit integer NULL
);

CREATE TABLE IF NOT EXISTS {schema}.nodes (
    node text COLLATE "C" PRIMARY KEY,
    names text[] NOT NULL,
    recurring_jobs jsonb NOT NULL,
    last_heartbeat_at timestamptz NOT NULL
);

CREATE TABLE IF NOT EXISTS {schema}.recurring_jobs (
    name text COLLATE "C" PRIMARY KEY,
    origin integer NOT NULL,
    state integer NOT NULL,
    state_before_orphan integer NULL,
    job_name text NOT NULL,
    schedule text NOT NULL,
    time_mode integer NOT NULL,
    time_zone text NULL,
    misfire_policy integer NOT NULL,
    overlap_policy integer NOT NULL,
    orphan_policy integer NOT NULL,
    allow_runtime_override boolean NOT NULL,
    payload text NULL,
    definition_hash text NULL,
    next_run_at timestamptz NULL,
    version bigint NOT NULL
);

-- Triggers find the active recurring jobs that are due by NextRunAt.
CREATE INDEX IF NOT EXISTS recurring_jobs_next_run ON {schema}.recurring_jobs (next_run_at, name) WHERE state = 0;
