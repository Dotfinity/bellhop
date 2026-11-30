-- Every statement is idempotent, so applying this migration again leaves the schema unchanged.
-- Nodes of the release before never write the new columns, so every job, batch, index entry and recurring row they
-- write is the default namespace's, and their heartbeats record no namespace. They read and claim with no namespace
-- filter, seeing every namespace's jobs: set a namespace other than the default only once every node of every
-- application sharing the store runs a release that writes it.

-- The namespace of each row a node writes, compared ordinally; rows from before this migration are the default's.
ALTER TABLE {schema}.jobs ADD COLUMN IF NOT EXISTS namespace text COLLATE "C" NOT NULL DEFAULT 'default';
ALTER TABLE {schema}.batches ADD COLUMN IF NOT EXISTS namespace text COLLATE "C" NOT NULL DEFAULT 'default';
ALTER TABLE {schema}.job_index ADD COLUMN IF NOT EXISTS namespace text COLLATE "C" NOT NULL DEFAULT 'default';
ALTER TABLE {schema}.recurring_jobs ADD COLUMN IF NOT EXISTS namespace text COLLATE "C" NOT NULL DEFAULT 'default';
ALTER TABLE {schema}.recurring_occurrences ADD COLUMN IF NOT EXISTS namespace text COLLATE "C" NOT NULL DEFAULT 'default';
ALTER TABLE {schema}.recurring_outcomes ADD COLUMN IF NOT EXISTS namespace text COLLATE "C" NOT NULL DEFAULT 'default';
ALTER TABLE {schema}.recurring_misses ADD COLUMN IF NOT EXISTS namespace text COLLATE "C" NOT NULL DEFAULT 'default';
-- No default: a node of the release before leaves it null, which tells a node that knows namespaces it is running.
ALTER TABLE {schema}.nodes ADD COLUMN IF NOT EXISTS namespace text COLLATE "C" NULL;

-- A unique key is held per namespace. The index keeps its name, which both releases recognise a lost race on the key
-- by, and its predicate; the key stays its first column, so the release before's lookup of a holder by key alone is
-- still an index probe. It accepts every row the index it replaces accepted.
DROP INDEX IF EXISTS {schema}.jobs_unique_key;
CREATE UNIQUE INDEX IF NOT EXISTS jobs_unique_key ON {schema}.jobs (unique_key, namespace)
    WHERE unique_key IS NOT NULL AND state IN (0, 1, 2, 4, 7, 8);

-- Claims: a namespace's waiting jobs of a queue in claim order. jobs_enqueued stays for the release before's claims.
CREATE INDEX IF NOT EXISTS jobs_enqueued_namespace ON {schema}.jobs (queue, namespace, priority DESC, enqueue_order)
    WHERE state = 1;
