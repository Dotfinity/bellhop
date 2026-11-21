-- Every statement is idempotent, so applying this migration again leaves the schema unchanged.
-- Nodes of the release before never write the new column, so no job they create is a batch member. They do not move
-- batches either: a member they finish, cancel or delete leaves its batch as it was, and its batch continuations
-- awaiting, so upgrade every node before creating batches.

-- A batch: its name, a label; its state, as BatchState's value; and how many members it was created with.
CREATE TABLE IF NOT EXISTS {schema}.batches (
    id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    name text NOT NULL,
    state integer NOT NULL,
    member_count integer NOT NULL,
    created_at timestamptz NOT NULL
);

-- The batch a job is a member of (continuation_condition null) or, for a batch continuation (OnBatchSucceeded or
-- OnBatchCompleted), the batch it continues; null for any other job. No foreign key: a batch continuation keeps the id
-- once its batch is removed.
ALTER TABLE {schema}.jobs ADD COLUMN IF NOT EXISTS batch_id bigint NULL;

-- A member's finish probes its batch's members by state, so a batch with many members costs it a few index pages.
CREATE INDEX IF NOT EXISTS jobs_batch_members ON {schema}.jobs (batch_id, state)
    WHERE batch_id IS NOT NULL AND continuation_condition IS NULL;
-- The awaiting batch continuations of each batch, which its move releases and its removal cancels.
CREATE INDEX IF NOT EXISTS jobs_awaiting_batch_continuations ON {schema}.jobs (batch_id)
    WHERE state = 7 AND continuation_condition IN (3, 4);
-- The batches that removal can take: every one that is no longer open.
CREATE INDEX IF NOT EXISTS batches_finished ON {schema}.batches (id) WHERE state <> 0;
