-- Every statement is idempotent, so applying this migration again leaves the schema unchanged.
-- Nodes of the release before never read or write dashboard launches.

-- The dashboard launches of each namespace, the newest a record keeps: who launched which job type, and what it created.
-- kind is LaunchKind as a number; job_id is the id of the job a run-now or scheduled launch created, as jobs.id, with no
-- foreign key, since a launch outlives its job; recurring_job_name is the recurring job a recurring launch added. Ids
-- come from the identity, so a namespace's newer launch has the higher id; the primary key leads with the namespace, so
-- a namespace's newest launches are one backward scan.
CREATE TABLE IF NOT EXISTS {schema}.launches (
    namespace text COLLATE "C" NOT NULL,
    id bigint GENERATED ALWAYS AS IDENTITY,
    kind integer NOT NULL,
    job_name text NOT NULL,
    job_id bigint NULL,
    recurring_job_name text NULL,
    launched_by text NOT NULL,
    launched_at timestamptz NOT NULL,
    PRIMARY KEY (namespace, id)
);
