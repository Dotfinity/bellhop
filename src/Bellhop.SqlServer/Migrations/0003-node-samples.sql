-- Every statement is idempotent, so applying this migration again leaves the schema unchanged.
-- Nodes of the release before never read or write node samples.

-- The metrics samples each node of a namespace takes of itself, for the dashboard's nodes page. A node and the time it
-- took the sample, by its own clock, name one sample, so a write retried after it landed stores nothing; worker nodes
-- remove the samples past their retention. Node ids never end in white space, so the binary collation compares them
-- exactly, case included, and orders them ordinally. A null concurrency and worker_utilisation is a node without the
-- worker; the two are null together.
IF OBJECT_ID(N'{schema}.node_samples', N'U') IS NULL
    CREATE TABLE {schema}.node_samples (
        namespace nvarchar(32) COLLATE Latin1_General_100_BIN2 NOT NULL,
        node nvarchar(200) COLLATE Latin1_General_100_BIN2 NOT NULL,
        taken_at datetime2(7) NOT NULL,
        cpu float NOT NULL,
        working_set bigint NOT NULL,
        gc_heap bigint NOT NULL,
        thread_pool_queue bigint NOT NULL,
        in_flight int NOT NULL,
        concurrency int NULL,
        worker_utilisation float NULL,
        CONSTRAINT node_samples_pkey PRIMARY KEY (namespace, node, taken_at)
    );

-- The samples of a namespace by when they were taken, for the reads of a recent window and the removal of old ones.
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'{schema}.node_samples') AND name = N'node_samples_taken_at')
    CREATE INDEX node_samples_taken_at ON {schema}.node_samples (namespace, taken_at);
