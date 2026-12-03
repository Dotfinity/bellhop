-- Every statement is idempotent, so applying this migration again leaves the schema unchanged.
-- Nodes of the release before work on it as they did: it only adds indexes.

-- The transitions into a finished state (Succeeded, DeadLettered, Cancelled) by state and time. A job has been in its
-- state since its latest transition, so retention walks each state's transitions oldest first up to that state's
-- cutoff, and reads nothing when no job has expired, however many finished jobs are kept. The job id is included so the
-- walk reads no table row for a transition it passes over. A statement that walks it repeats its filter as it is written
-- here, so the optimizer matches the filtered index whatever else the statement says of the state.
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'{schema}.job_transitions') AND name = N'job_transitions_finished')
    CREATE INDEX job_transitions_finished ON {schema}.job_transitions (to_state, at, id) INCLUDE (job_id)
        WHERE to_state IN (3, 5, 6);
