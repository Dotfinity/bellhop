-- Every statement is idempotent, so applying this migration again leaves the schema unchanged.
-- Nodes of the release before never write the new column, so no job they create is a continuation. They do not resolve
-- continuations either: a job they finish or cancel leaves its continuations awaiting, so upgrade every node before
-- adding continuations.

-- Which outcome of its parent (parent_id) releases a continuation, as ContinuationCondition's value; null for any other job.
ALTER TABLE {schema}.jobs ADD COLUMN IF NOT EXISTS continuation_condition integer NULL;

-- The awaiting continuations of each parent, which the parent's outcome resolves in the same write: for a job with none,
-- that write is one probe of an index that holds only awaiting continuations.
CREATE INDEX IF NOT EXISTS jobs_awaiting_continuations ON {schema}.jobs (parent_id)
    WHERE state = 7 AND continuation_condition IS NOT NULL;
