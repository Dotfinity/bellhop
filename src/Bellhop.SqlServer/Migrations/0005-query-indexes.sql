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

-- The dashboard's jobs list, newest first, an index for each filter it seeks by: the state (which also serves the dead
-- letters, and the overview's counts by state from the index alone), the name and the queue, each led by the namespace,
-- the parent, which only a job another job created has, and the creation time, whose range the list reads and sorts by
-- id, or, for a range of many jobs, walks the ids down from the newest: ids rise with creation time but not strictly. A
-- filter that matches fewer jobs than a page reads those jobs, not the table. Each is written on every job created and
-- every change of a job's state. Each is filtered on a term that holds for every job, namespace <> N'', which only the
-- dashboard's statements name: a plan made for any namespace cannot match it, so the other statements keep the filtered
-- indexes they were written for. The statements that use them repeat the filters.
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'{schema}.jobs') AND name = N'jobs_by_state')
    CREATE INDEX jobs_by_state ON {schema}.jobs (namespace, state, id) WHERE namespace <> N'';
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'{schema}.jobs') AND name = N'jobs_by_name')
    CREATE INDEX jobs_by_name ON {schema}.jobs (namespace, name, id) WHERE namespace <> N'';
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'{schema}.jobs') AND name = N'jobs_by_queue')
    CREATE INDEX jobs_by_queue ON {schema}.jobs (namespace, queue, id) WHERE namespace <> N'';
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'{schema}.jobs') AND name = N'jobs_by_parent')
    CREATE INDEX jobs_by_parent ON {schema}.jobs (parent_id, id) WHERE parent_id IS NOT NULL AND namespace <> N'';
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'{schema}.jobs') AND name = N'jobs_by_created')
    CREATE INDEX jobs_by_created ON {schema}.jobs (namespace, created_at) WHERE namespace <> N'';

-- The overview's failed attempts within its window (the successes are read from job_transitions_finished). The count
-- repeats the filter.
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'{schema}.job_transitions') AND name = N'job_transitions_failed_at')
    CREATE INDEX job_transitions_failed_at ON {schema}.job_transitions (at) INCLUDE (job_id)
        WHERE reason IN (6, 7, 8, 9, 10, 11, 16);

-- The dashboard's page of recurring jobs, led by the namespace and read in name order from the page's cursor: the
-- primary key leads with the name alone, so a page would read past every other namespace's rows. Filtered as the jobs'
-- indexes above are; the statement that uses it repeats the filter.
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'{schema}.recurring_jobs') AND name = N'recurring_jobs_by_namespace')
    CREATE INDEX recurring_jobs_by_namespace ON {schema}.recurring_jobs (namespace, name) WHERE namespace <> N'';

-- The dashboard's page of API keys, led by the namespace and the dashboard the keys were created on, so a dashboard
-- reads its own keys in name order from the page's cursor and never another dashboard's. It holds every column the page
-- reads: without them the optimizer walked the primary key through every dashboard's keys rather than look each row up,
-- and the page cannot name the index, as the store also runs on a schema without it. Filtered as the jobs' indexes
-- above are; the page repeats the filter.
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'{schema}.api_keys') AND name = N'api_keys_by_dashboard')
    CREATE INDEX api_keys_by_dashboard ON {schema}.api_keys (namespace, dashboard, name)
        INCLUDE (scope, key_hash, created_by, created_at, expires_at, state) WHERE namespace <> N'';

-- The active keys that expire, by expiry, so marking the expired ones reads only those due, not every key of the
-- namespace. The update finds the due keys' names here and repeats the state filter.
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'{schema}.api_keys') AND name = N'api_keys_expiring')
    CREATE INDEX api_keys_expiring ON {schema}.api_keys (namespace, expires_at) WHERE state = 0;

-- The nodes of a namespace by their latest heartbeat: the dashboard's pages of the nodes seen since a time and the
-- overview's latest heartbeat read the recent ones alone, not every node that ever ran. Not filtered, as a node that
-- records no namespace is read under the null one.
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'{schema}.nodes') AND name = N'nodes_by_heartbeat')
    CREATE INDEX nodes_by_heartbeat ON {schema}.nodes (namespace, last_heartbeat_at);
