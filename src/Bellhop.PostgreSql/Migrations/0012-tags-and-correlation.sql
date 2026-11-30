-- Every statement is idempotent, so applying this migration again leaves the schema unchanged.
-- Nodes of the release before never write the new columns or the index entries that go with them, so a job they create
-- carries no tag and no correlation id and is found by neither in the secondary index, and a waiting occurrence they
-- store starts a job without them. They store a job's parameters only once it finishes, as before. A waiting occurrence
-- stored by a node of this release and started by one of the release before starts a job without its tags, correlation
-- id and parameters, and its row keeps the three columns, which that node does not clear.

-- The job's tags, each 'key' or 'key:value', distinct and in the order they were first set; empty when it has none.
-- The secondary index holds an entry under 'tag' for each, written in the same statement.
ALTER TABLE {schema}.jobs ADD COLUMN IF NOT EXISTS tags text[] NOT NULL DEFAULT '{}';
-- The job's correlation id, never changed once stored, with its entry under 'correlationId' in the secondary index;
-- null only for a job created by a node of the release before.
ALTER TABLE {schema}.jobs ADD COLUMN IF NOT EXISTS correlation_id text NULL;

-- A waiting occurrence keeps its job's tags, correlation id and parameters with the rest of the job; null once it
-- started or was skipped.
ALTER TABLE {schema}.recurring_occurrences ADD COLUMN IF NOT EXISTS tags text[] NULL;
ALTER TABLE {schema}.recurring_occurrences ADD COLUMN IF NOT EXISTS correlation_id text NULL;
ALTER TABLE {schema}.recurring_occurrences ADD COLUMN IF NOT EXISTS parameters jsonb NULL;
