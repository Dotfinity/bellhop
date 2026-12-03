-- Every statement is idempotent, so applying this migration again leaves the schema unchanged.
-- Nodes of the release before work on it as they did: it only adds indexes.

-- The transitions into a finished state (Succeeded, DeadLettered, Cancelled) by state and time. A job has been in its
-- state since its latest transition, so retention walks each state's transitions oldest first up to that state's
-- cutoff, and reads nothing when no job has expired, however many finished jobs are kept. The job id is included so the
-- walk reads no table row for a transition it passes over.
CREATE INDEX IF NOT EXISTS job_transitions_finished ON {schema}.job_transitions (to_state, at, id) INCLUDE (job_id)
    WHERE to_state IN (3, 5, 6);
