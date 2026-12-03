-- Every statement is idempotent, so applying this migration again leaves the schema unchanged.

-- The dashboard launches of every namespace, the newest a record keeps: who launched which job type, and what it
-- created. kind is LaunchKind; job_id is the id of the job a run-now or scheduled launch created, as jobs.id, with no
-- foreign key, since a launch outlives its job; recurring_job_name is the recurring job a recurring launch added. Ids
-- are never reused, so a namespace's newer launch has the higher id, and the index reads a namespace's newest first.
CREATE TABLE IF NOT EXISTS "{prefix}_launches" (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    namespace TEXT NOT NULL,
    kind INTEGER NOT NULL,
    job_name TEXT NOT NULL,
    job_id INTEGER NULL,
    recurring_job_name TEXT NULL,
    launched_by TEXT NOT NULL,
    launched_at INTEGER NOT NULL
);

CREATE INDEX IF NOT EXISTS "{prefix}_launches_namespace" ON "{prefix}_launches" (namespace, id);
