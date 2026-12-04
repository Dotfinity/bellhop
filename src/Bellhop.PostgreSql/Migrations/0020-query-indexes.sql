-- Every statement is idempotent, so applying this migration again leaves the schema unchanged.
-- Nodes of the release before work on it as they did: it only adds indexes.

-- The transitions into a finished state (Succeeded, DeadLettered, Cancelled) by state and time. A job has been in its
-- state since its latest transition, so retention walks each state's transitions oldest first up to that state's
-- cutoff, and reads nothing when no job has expired, however many finished jobs are kept. The job id is included so the
-- walk reads no table row for a transition it passes over.
CREATE INDEX IF NOT EXISTS job_transitions_finished ON {schema}.job_transitions (to_state, at, id) INCLUDE (job_id)
    WHERE to_state IN (3, 5, 6);

-- The dashboard's jobs list, newest first, an index for each filter it seeks by: the state (which also serves the dead
-- letters, and the overview's counts by state from the index alone), the name and the queue, each led by the namespace,
-- and the parent, which only a job another job created has. A filter that matches fewer jobs than a page reads those
-- jobs, not the table. Each is written on every job created and every change of a job's state.
CREATE INDEX IF NOT EXISTS jobs_by_state ON {schema}.jobs (namespace, state, id);
CREATE INDEX IF NOT EXISTS jobs_by_name ON {schema}.jobs (namespace, name, id);
CREATE INDEX IF NOT EXISTS jobs_by_queue ON {schema}.jobs (namespace, queue, id);
CREATE INDEX IF NOT EXISTS jobs_by_parent ON {schema}.jobs (parent_id, id) WHERE parent_id IS NOT NULL;
-- The jobs list's creation time range. Ids rise with creation time but not strictly, so a range cannot be turned into
-- one of ids: the list reads the jobs created in it and sorts them by id, or, for a range of many jobs, walks the ids
-- down from the newest.
CREATE INDEX IF NOT EXISTS jobs_by_created ON {schema}.jobs (namespace, created_at);

-- The overview's failed attempts within its window (the successes are read from job_transitions_finished).
CREATE INDEX IF NOT EXISTS job_transitions_failed_at ON {schema}.job_transitions (at) INCLUDE (job_id)
    WHERE reason IN (6, 7, 8, 9, 10, 11, 16);

-- The dashboard's pages of nodes and recurring jobs, each led by the namespace and read in name order from the page's
-- cursor: the primary keys lead with the name alone, so a page would read past every other namespace's rows. A node
-- of a release before namespaces records none and is read under the null namespace.
CREATE INDEX IF NOT EXISTS nodes_by_namespace ON {schema}.nodes (namespace, node);
CREATE INDEX IF NOT EXISTS recurring_jobs_by_namespace ON {schema}.recurring_jobs (namespace, name);

-- The dashboard's page of API keys, led by the namespace and the dashboard the keys were created on, so a dashboard
-- reads its own keys in name order from the page's cursor and never another dashboard's.
CREATE INDEX IF NOT EXISTS api_keys_by_dashboard ON {schema}.api_keys (namespace, dashboard, name);

-- The active keys that expire, by expiry, so marking the expired ones reads only those due, not every key of the
-- namespace. The update repeats the state term.
CREATE INDEX IF NOT EXISTS api_keys_expiring ON {schema}.api_keys (namespace, expires_at) WHERE state = 0;

-- The nodes of a namespace by their latest heartbeat: the dashboard's pages of the nodes seen since a time and the
-- overview's latest heartbeat read the recent ones alone, not every node that ever ran.
CREATE INDEX IF NOT EXISTS nodes_by_heartbeat ON {schema}.nodes (namespace, last_heartbeat_at);
