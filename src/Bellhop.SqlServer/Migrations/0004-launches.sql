-- Every statement is idempotent, so applying this migration again leaves the schema unchanged.
-- Nodes of the release before never read or write dashboard launches.

-- The dashboard launches of each namespace, the newest a record keeps: who launched which job type, and what it
-- created. kind is LaunchKind as a number; job_id is the id of the job a run-now or scheduled launch created, as jobs.id,
-- with no foreign key, since a launch outlives its job; recurring_job_name is the recurring job a recurring launch
-- added. Ids come from the identity, drawn under the namespace's launches lock, so a namespace's newer launch has the
-- higher id; the primary key leads with the namespace, so a namespace's newest launches are one backward seek.
IF OBJECT_ID(N'{schema}.launches', N'U') IS NULL
    CREATE TABLE {schema}.launches (
        namespace nvarchar(32) COLLATE Latin1_General_100_BIN2 NOT NULL,
        id bigint IDENTITY(1, 1) NOT NULL,
        kind int NOT NULL,
        job_name nvarchar(200) COLLATE Latin1_General_100_BIN2 NOT NULL,
        job_id bigint NULL,
        recurring_job_name nvarchar(200) COLLATE Latin1_General_100_BIN2 NULL,
        launched_by nvarchar(1000) NOT NULL,
        launched_at datetime2(7) NOT NULL,
        CONSTRAINT launches_pkey PRIMARY KEY (namespace, id)
    );
