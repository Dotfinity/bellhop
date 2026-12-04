-- Every statement is idempotent, so applying this migration again leaves the schema unchanged.
-- Nodes of the release before work on it as they did: it only adds indexes.

-- The transitions into a finished state (Succeeded, DeadLettered, Cancelled) by state and time. A job has been in its
-- state since its latest transition, so retention walks each state's transitions oldest first up to that state's
-- cutoff, never past it however many finished jobs are kept; it does read past the transitions before the cutoff that
-- give no job, such as other namespaces' kept by a longer retention. The job id is in the key so the walk reads no
-- table row for a transition it passes over. A statement that walks it repeats its WHERE term as it is written here:
-- SQLite uses a partial index only for a query that has the index's own terms.
CREATE INDEX IF NOT EXISTS "{prefix}_job_transitions_finished" ON "{prefix}_job_transitions" (to_state, at, job_id)
    WHERE to_state IN (3, 5, 6);

-- The dashboard's jobs list, newest first, an index for each filter it seeks by: the state (which also serves the dead
-- letters, and the overview's counts by state from the index alone), the name and the queue, each led by the namespace,
-- the parent, which only a job another job created has, and the creation time, whose range the list reads from the
-- index alone and sorts by id, as ids rise with creation time but not strictly. A filter that matches fewer jobs than a
-- page reads those jobs, not the table. Each is written on every job created and every change of a job's state.
-- Each is partial on a term that holds for every job, namespace <> '', which only the dashboard's statements name, so
-- SQLite never plans another statement with them: planning without statistics, it took jobs_by_state over the claim's,
-- promotion's and lease recovery's own partial indexes for any statement that names a namespace and a state. The
-- statements that use them repeat the terms.
CREATE INDEX IF NOT EXISTS "{prefix}_jobs_by_state" ON "{prefix}_jobs" (namespace, state, id) WHERE namespace <> '';
CREATE INDEX IF NOT EXISTS "{prefix}_jobs_by_name" ON "{prefix}_jobs" (namespace, name, id) WHERE namespace <> '';
CREATE INDEX IF NOT EXISTS "{prefix}_jobs_by_queue" ON "{prefix}_jobs" (namespace, queue, id) WHERE namespace <> '';
CREATE INDEX IF NOT EXISTS "{prefix}_jobs_by_parent" ON "{prefix}_jobs" (parent_id, id)
    WHERE parent_id IS NOT NULL AND namespace <> '';
CREATE INDEX IF NOT EXISTS "{prefix}_jobs_by_created" ON "{prefix}_jobs" (namespace, created_at) WHERE namespace <> '';

-- The dashboard's jobs list without a filter: the namespace's jobs newest first, by the id each entry ends with, so a
-- namespace with few jobs reads those, not every other namespace's on the way. A job's namespace never changes, so it is
-- written only when a job is created or removed. Partial on namespace <> '', as the indexes above are.
CREATE INDEX IF NOT EXISTS "{prefix}_jobs_by_namespace" ON "{prefix}_jobs" (namespace) WHERE namespace <> '';

-- The overview's failed attempts within its window (the successes are read from the finished transitions above). The
-- count repeats the WHERE term.
CREATE INDEX IF NOT EXISTS "{prefix}_job_transitions_failed_at" ON "{prefix}_job_transitions" (at, job_id)
    WHERE reason IN (6, 7, 8, 9, 10, 11, 16);

-- The dashboard's page of recurring jobs, led by the namespace and read in name order from the page's cursor: the
-- primary key leads with the name alone, so a page would read past every other namespace's rows. Partial on
-- namespace <> '', as the jobs' indexes above are, so no other statement on the table is planned with it; the statement
-- that uses it repeats the term.
CREATE INDEX IF NOT EXISTS "{prefix}_recurring_jobs_by_namespace" ON "{prefix}_recurring_jobs" (namespace, name)
    WHERE namespace <> '';

-- The dashboard's page of API keys, led by the namespace and the dashboard the keys were created on, so a dashboard
-- reads its own keys in name order from the page's cursor and never another dashboard's. Partial on namespace <> '', as
-- the indexes above are; the page repeats the term.
CREATE INDEX IF NOT EXISTS "{prefix}_api_keys_by_dashboard" ON "{prefix}_api_keys" (namespace, dashboard, name)
    WHERE namespace <> '';

-- The active keys that expire, by expiry, so marking the expired ones reads only those due, not every key of the
-- namespace. The update repeats the state term.
CREATE INDEX IF NOT EXISTS "{prefix}_api_keys_expiring" ON "{prefix}_api_keys" (namespace, expires_at) WHERE state = 0;

-- The nodes of a namespace by their latest heartbeat: the dashboard's pages of the nodes seen since a time and the
-- overview's latest heartbeat read the recent ones alone, not every node that ever ran. Partial on namespace <> '', as
-- the indexes above are; the statements that use it repeat the term.
CREATE INDEX IF NOT EXISTS "{prefix}_nodes_by_heartbeat" ON "{prefix}_nodes" (namespace, last_heartbeat_at)
    WHERE namespace <> '';
