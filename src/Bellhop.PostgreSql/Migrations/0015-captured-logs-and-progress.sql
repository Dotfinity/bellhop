-- Every statement is idempotent, so applying this migration again leaves the schema unchanged.
-- Nodes of the release before never write a job's captured log or progress, and never read them: the jobs they run
-- keep the columns' defaults and have no log lines. Deleting a job or removing it by retention on such a node still
-- removes its log lines, through the foreign key's cascade.

-- The latest progress the job's handler reported, with the job's attempt when it did and the database's time; null
-- until one is reported. A requeue keeps it.
ALTER TABLE {schema}.jobs ADD COLUMN IF NOT EXISTS progress double precision NULL;
ALTER TABLE {schema}.jobs ADD COLUMN IF NOT EXISTS progress_message text NULL;
ALTER TABLE {schema}.jobs ADD COLUMN IF NOT EXISTS progress_attempt integer NULL;
ALTER TABLE {schema}.jobs ADD COLUMN IF NOT EXISTS progress_at timestamptz NULL;
-- The sum of the sizes of the job's log lines, and whether lines written after the last one were dropped, after which
-- no line is added.
ALTER TABLE {schema}.jobs ADD COLUMN IF NOT EXISTS log_size bigint NOT NULL DEFAULT 0;
ALTER TABLE {schema}.jobs ADD COLUMN IF NOT EXISTS log_truncated boolean NOT NULL DEFAULT false;

-- A job's captured log lines, from every attempt, numbered from 1 in the order they were written. A line's
-- properties are its keys and values at the same positions; a value may be null. The size is the line's as the node
-- counted it against the job's limit.
CREATE TABLE IF NOT EXISTS {schema}.job_log_lines (
    job_id bigint NOT NULL REFERENCES {schema}.jobs (id) ON DELETE CASCADE,
    line_no integer NOT NULL,
    attempt integer NOT NULL,
    logged_at timestamptz NOT NULL,
    level smallint NOT NULL,
    category text NOT NULL,
    message text NOT NULL,
    property_keys text[] NOT NULL,
    property_values text[] NOT NULL,
    exception text NULL,
    size bigint NOT NULL,
    PRIMARY KEY (job_id, line_no)
);
