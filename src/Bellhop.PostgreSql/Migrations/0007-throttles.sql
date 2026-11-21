-- Every statement is idempotent, so applying this migration again leaves the schema unchanged.
-- Nodes of the release before never write the new columns, so a job they create has no throttle key and is not
-- LongRunning. They do not judge throttles either: a job they claim is never held back by its keys and records no
-- start, so upgrade every node before setting throttles or enqueuing jobs with keys.

-- The job's concurrency key, filled at enqueue, and its rate-limit key, both compared ordinally; null for none.
ALTER TABLE {schema}.jobs ADD COLUMN IF NOT EXISTS concurrency_key text COLLATE "C" NULL;
ALTER TABLE {schema}.jobs ADD COLUMN IF NOT EXISTS rate_limit_key text COLLATE "C" NULL;
-- Whether the job counts against the claiming worker's LongRunning limit.
ALTER TABLE {schema}.jobs ADD COLUMN IF NOT EXISTS long_running boolean NOT NULL DEFAULT false;

-- A waiting occurrence keeps its job's throttles with the rest of the job; null once it started or was skipped.
ALTER TABLE {schema}.recurring_occurrences ADD COLUMN IF NOT EXISTS concurrency_key text COLLATE "C" NULL;
ALTER TABLE {schema}.recurring_occurrences ADD COLUMN IF NOT EXISTS rate_limit_key text COLLATE "C" NULL;
ALTER TABLE {schema}.recurring_occurrences ADD COLUMN IF NOT EXISTS long_running boolean NULL;

-- The operators' settings of each throttle key: a concurrency key's Max (1 when null) and a rate-limit key's limit,
-- its window in .NET ticks and whether the window slides. A key has a row only while something is set.
CREATE TABLE IF NOT EXISTS {schema}.throttles (
    key text COLLATE "C" PRIMARY KEY,
    concurrency_key_max integer NULL CHECK (concurrency_key_max >= 1),
    rate_limit integer NULL CHECK (rate_limit >= 1),
    window_ticks bigint NULL CHECK (window_ticks >= 10000 AND window_ticks % 10000 = 0 AND window_ticks <= 25920000000000),
    sliding boolean NULL,
    CHECK ((rate_limit IS NULL) = (window_ticks IS NULL) AND (rate_limit IS NULL) = (sliding IS NULL)),
    CHECK (concurrency_key_max IS NOT NULL OR rate_limit IS NOT NULL)
);

-- The recorded starts of each rate-limited key: only its latest rate_limit of them are kept, and none once the key's
-- rate limit is removed.
CREATE TABLE IF NOT EXISTS {schema}.throttle_starts (
    id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    key text COLLATE "C" NOT NULL,
    started_at timestamptz NOT NULL
);

CREATE INDEX IF NOT EXISTS throttle_starts_key ON {schema}.throttle_starts (key, started_at, id);

-- A claim counts the processing jobs of each concurrency key, and the processing LongRunning jobs of its node.
CREATE INDEX IF NOT EXISTS jobs_processing_concurrency_key ON {schema}.jobs (concurrency_key)
    WHERE state = 2 AND concurrency_key IS NOT NULL;
CREATE INDEX IF NOT EXISTS jobs_processing_long_running ON {schema}.jobs (lease_owner)
    WHERE state = 2 AND long_running;
-- A claim takes the limits lock while a job with a throttle key waits in its queues.
CREATE INDEX IF NOT EXISTS jobs_enqueued_throttled ON {schema}.jobs (queue, name)
    WHERE state = 1 AND (concurrency_key IS NOT NULL OR rate_limit_key IS NOT NULL);
