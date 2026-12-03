-- Every statement is idempotent, so applying this migration again leaves the schema unchanged.
-- Nodes of the release before work on it as they did: it only adds indexes.

-- The transitions into a finished state (Succeeded, DeadLettered, Cancelled) by state and time. A job has been in its
-- state since its latest transition, so retention walks each state's transitions oldest first up to that state's
-- cutoff, and reads nothing when no job has expired, however many finished jobs are kept. The job id is in the key so
-- the walk reads no table row for a transition it passes over. A statement that walks it repeats its WHERE term as it
-- is written here: SQLite uses a partial index only for a query that has the index's own terms.
CREATE INDEX IF NOT EXISTS "{prefix}_job_transitions_finished" ON "{prefix}_job_transitions" (to_state, at, job_id)
    WHERE to_state IN (3, 5, 6);
