-- Every statement is idempotent, so applying this migration again leaves the schema unchanged.

-- The metrics samples each node of every namespace takes of itself, for the dashboard's nodes page. A node and the time
-- it took the sample, by its own clock, as UTC ticks, name one sample, so a write retried after it landed stores
-- nothing; worker nodes remove the samples past their retention. Node ids compare byte by byte (the BINARY collation).
-- A null concurrency and worker_utilisation is a node without the worker; the two are null together.
CREATE TABLE IF NOT EXISTS "{prefix}_node_samples" (
    namespace TEXT NOT NULL,
    node TEXT NOT NULL,
    taken_at INTEGER NOT NULL,
    cpu REAL NOT NULL,
    working_set INTEGER NOT NULL,
    gc_heap INTEGER NOT NULL,
    thread_pool_queue INTEGER NOT NULL,
    in_flight INTEGER NOT NULL,
    concurrency INTEGER NULL,
    worker_utilisation REAL NULL,
    PRIMARY KEY (namespace, node, taken_at)
);

-- The samples of a namespace by when they were taken, for the reads of a recent window and the removal of old ones.
CREATE INDEX IF NOT EXISTS "{prefix}_node_samples_taken_at" ON "{prefix}_node_samples" (namespace, taken_at);
