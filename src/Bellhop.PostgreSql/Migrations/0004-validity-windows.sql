-- Every statement is idempotent, so applying this migration again leaves the schema unchanged.
-- Nodes of the release before never write the new columns, so a job they create has no validity window.

-- A recurring job's validity window: the first and last instants of its schedule it is triggered for; null for no bound.
ALTER TABLE {schema}.recurring_jobs ADD COLUMN IF NOT EXISTS active_from timestamptz NULL;
ALTER TABLE {schema}.recurring_jobs ADD COLUMN IF NOT EXISTS active_until timestamptz NULL;
