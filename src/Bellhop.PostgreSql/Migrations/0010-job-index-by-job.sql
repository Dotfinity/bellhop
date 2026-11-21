-- Every statement is idempotent, so applying this migration again leaves the schema unchanged.
-- Nodes of the release before work on it as they did: it only adds an index.

-- A job's index entries by its id, which deleting a job, retention and the removal of batches delete them by; the
-- primary key starts with index_name, so without this each of those deletes scans the whole table.
CREATE INDEX IF NOT EXISTS job_index_job ON {schema}.job_index (job_id);
