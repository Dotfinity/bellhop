# The SQLite store

The SQLite store keeps Bellhop's jobs in a SQLite database file. It is meant for development and small deployments that run a single node.

> **One node per file.** Pointing two nodes at one database file, as two processes or as two hosts in one process, is unsupported and its behaviour is undefined. Bellhop does not check for it. When you need more than one node, use [PostgreSQL](postgresql.md).

## Setting up the store

Add the package and register the store:

```bash
dotnet add package Bellhop.Sqlite --prerelease
```

Then call `bellhop.UseSqlite(connectionString)`.

## The database file and its tables

- Bellhop keeps its tables in the file under a prefix, `bellhop_` by default, and touches nothing else in it. `UseSqlite(connectionString, options => options.TablePrefix = "jobs")` gives `jobs_` tables.
- The connection string names a database file, such as `Data Source=jobs.db`. Bellhop never logs the connection string.
- An in-memory database and a read-only connection string are refused when the store is created, since each connection would see a database of its own, or none it can write.

While `Bellhop:AutoMigrate` is on, its default, the node creates or upgrades the tables when it starts, inside a SQLite write transaction. It turns on write-ahead logging (WAL) for the file, so reads run beside the one writer. A file whose file system cannot keep WAL, such as some network shares, fails the migration.

To apply the tables by hand instead, turn `Bellhop:AutoMigrate` off and run the script from `BellhopSchema.GetScript(BellhopSchema.Sqlite, fromVersion)` with `sqlite3 -bail <file> < script.sql`.

## Clock, writes and polling

- The store's clock is the host's `TimeProvider`, since there is no database server to ask. A `FakeTimeProvider` registered in tests therefore drives every due time, lease and retention judgement.
- SQLite has one writer at a time, so the node's writes take turns.
- The store does not wake workers when work arrives: an idle node finds a new job at its next poll, within `PollInterval`.

## Creating a job in your own transaction

[Creating a job in your own transaction](../concepts.md#enqueueing-inside-the-applications-transaction) works with a `SqliteTransaction` on the same file (`connection.BeginTransaction()`, which takes the write lock at once).

- While that transaction is open the node's own writes wait for it, up to the connection string's `Default Timeout` (30 seconds by default), then fail and are retried at the next poll. Keep such transactions short.
- A job id returned inside a transaction that rolls back names no job, and SQLite may give it to the next job created.

## Upgrading from an earlier release

With `Bellhop:AutoMigrate` off, apply the tables up to version 4 before you start a node of this release: the node refuses to start on an earlier version.

<details markdown="1">
<summary>What versions 2 to 5 add, and nodes of the release before</summary>

- **Version 2** adds the dashboard's API keys.
- **Version 3** adds the node samples, which every running node writes every interval.
- **Version 4** adds the dashboard's launches.
- **Version 5** adds indexes of the jobs, the job transitions, the nodes, the recurring jobs and the API keys and changes no table.

A node of the release before keeps working on versions 2, 3 and 4, because it never reads or writes a key, a sample or a launch. It keeps working on version 5 too.

</details>

<details markdown="1">
<summary>Running this release on version 4, and what version 5's indexes cost</summary>

A node of this release also runs on version 4. Without the indexes of version 5:

- retention cleanup removes the same jobs but reads every finished job's history on each run;
- the dashboard's jobs list, dead letters and overview counts read every job when a filter matches fewer jobs than a page;
- the jobs list without a filter, of a namespace with few jobs, also reads past the other namespaces' jobs;
- the dashboard's pages of nodes and recurring jobs read past the other namespaces' rows;
- the dashboard's page of API keys and the marking of expired keys read every key of the namespace.

Five of the new indexes of the jobs, by state, name, queue, parent and creation time, are written on every job created and every change of a job's state. The sixth, by namespace, is written only when a job is created or removed.

</details>

## Next steps

- [The PostgreSQL store](postgresql.md): the store for more than one node.
- [Sharing a store between applications](sharing-a-store.md): namespaces, and why applications cannot share a SQLite file.
- [Option reference](../options.md): each store's options, and `Bellhop:AutoMigrate`.
- [Upgrading](../upgrading/README.md): what an upgrade between releases needs.
- [Health checks](../health-checks.md): what the readiness check reports while the store does not answer.
