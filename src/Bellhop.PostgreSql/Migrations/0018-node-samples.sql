-- Every statement is idempotent, so applying this migration again leaves the schema unchanged.
-- Nodes of the release before never read or write node samples.

-- The metrics samples each node of a namespace takes of itself, for the dashboard's nodes page. A node and the time it
-- took the sample, by its own clock, name one sample, so a write retried after it landed stores nothing; worker nodes
-- remove the samples past their retention. Node ids compare ordinally, as they are read. A null concurrency and worker
-- utilisation is a node without the worker; the two are null together.
CREATE TABLE IF NOT EXISTS {schema}.node_samples (
    namespace text COLLATE "C" NOT NULL,
    node text COLLATE "C" NOT NULL,
    taken_at timestamptz NOT NULL,
    cpu double precision NOT NULL,
    working_set bigint NOT NULL,
    gc_heap bigint NOT NULL,
    thread_pool_queue bigint NOT NULL,
    in_flight integer NOT NULL,
    concurrency integer NULL,
    worker_utilisation double precision NULL,
    PRIMARY KEY (namespace, node, taken_at)
);

-- The samples of a namespace by when they were taken, for the reads of a recent window and the removal of old ones.
CREATE INDEX IF NOT EXISTS node_samples_taken_at ON {schema}.node_samples (namespace, taken_at);
