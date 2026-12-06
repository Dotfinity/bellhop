# The SQL stores

Where the PostgreSQL, SQLite and SQL Server stores keep Bellhop's tables, how each schema is migrated and upgraded, and what each store needs from its database. The last section covers applications that share one store.

## PostgreSQL

The PostgreSQL store (`dotnet add package Bellhop.PostgreSql --prerelease`, then `bellhop.UsePostgres(connectionString)`) keeps its tables in a schema of its own, `bellhop` by default, and nothing outside it. `UsePostgres(connectionString, options => options.Schema = "jobs")` changes the name.

### Schema, migration and permissions

While `Bellhop:AutoMigrate` is on, its default, the first node to start creates or upgrades the schema, under a lock so that nodes starting together migrate it once. To have a DBA apply changes instead, turn it off and give them the script from `BellhopSchema.GetScript(BellhopSchema.Postgres, fromVersion)`.

With `Bellhop:AutoMigrate` off, the nodes' role needs no more than:

- `USAGE` on the schema;
- `SELECT`, `INSERT`, `UPDATE` and `DELETE` on its tables;
- `USAGE` on its sequences, which give jobs their ids, enqueue order and lease tokens.

Migrating needs the right to create objects in the schema as well.

### Connection and server settings

- The connection string comes from configuration, never from code: user secrets while you develop, your host's secret store or environment variables in production. Bellhop never logs it.
- Bellhop's SQL uses nothing newer than PostgreSQL 12, and it is tested on PostgreSQL 18.
- The store wakes idle nodes through `LISTEN`/`NOTIFY` on its own connection. `UseRedisNotifications` (Bellhop.Redis) adds wake-ups through Redis, as [Waking nodes through Redis](#waking-nodes-through-redis) describes. It is meant for stores without their own, but works here too.

Leave the database's `default_transaction_isolation` at `read committed`, PostgreSQL's default. A [continuation](concepts.md#continuations-and-chains) is resolved by a second statement in its parent's write, which must see a continuation added while that write waited. Under `repeatable read` it would not, and the continuation would keep awaiting. A [batch](concepts.md#batches) is moved the same way, by a statement that must see the other members that finished while its member's write waited for the batch.

### Upgrading PostgreSQL from an earlier release

With `Bellhop:AutoMigrate` off, apply every migration up to the dashboard launches (schema version 19) before you start a node of this release: it refuses to start on any earlier version. The script from `BellhopSchema.GetScript(BellhopSchema.Postgres, fromVersion)` takes the schema from any earlier version to the newest, 20, in one run.

<details markdown="1">
<summary>What a node of this release needs from each schema version</summary>

It refuses to start below version 19 because:

- every statement it runs on a job reads or writes the columns of versions 12, 13 and 15;
- every statement it runs on a notification delivery reads the columns of version 14;
- its heartbeats, failed attempts and alerts write the columns of version 16;
- a dashboard that requires API keys reads the keys of version 17 on every request that presents one;
- every running node writes a metrics sample of itself to version 18's table every interval;
- a dashboard records every launch in, and lists the recent ones from, the launches of version 19.

Job results are version 8. Apply it before any node of this release runs jobs, with `Bellhop:AutoMigrate` on or by your DBA's script. On version 7 such a node's requeues fail, and so does every success of a job that returns a result.

</details>

A node of the release before keeps working on the new schema, with limits. Upgrade every node before you:

- use continuations or chains (`ContinueWithAsync`, `ChainAsync`);
- create batches (`CreateBatchAsync`);
- rely on the dashboard's tag and correlation-id filters.

To keep a dead letter from being alerted twice, upgrade the nodes with the alerts registration in one step, or take the registration off the nodes of the release before first.

<details markdown="1">
<summary>What a node of the release before does on the new schema</summary>

- **Continuations and chains.** When it finishes or cancels a job it does not resolve that job's continuations, which then keep awaiting until an operator cancels them.
- **Batches.** It never moves a batch. When it finishes, cancels or deletes a member, the batch stays open and its batch continuations keep awaiting, even once every member has finished, until an operator cancels them. It also deletes or removes a job without cancelling the job's awaiting continuations.
- **Job results (version 8).** A job it requeues keeps its earlier result. `GetResultAsync` then returns that result again once the job succeeds on that node, since that node stores no new one.
- **Tags and correlation ids (versions 12 and 13).** The jobs it creates carry no tags or correlation id, so the dashboard's tag and correlation-id filters do not find them.
- **Job logs and progress (version 15).** It never writes or reads a job's log or progress. Deleting a job or removing it by retention still removes the job's log lines, through the table's cascading foreign key.
- **Alerts (version 16).** The failed attempts it records carry no attempt number, so a `RepeatedFailures` rule cannot count them. It records no clean stop, so a `NodeLost` rule reports it lost after a rolling deploy stops it.
- **API keys, node samples and launches (versions 17, 18 and 19).** It never reads or writes a key, a sample or a launch.
- **Indexes (version 20).** It keeps working on them.

While a node of the release before holds the notification lease, it alerts only the dead letters it made itself, from its own memory, and its deliveries mark no event delivered. The lease can then move to a node of this release whose `DeadLettered` rule is already recorded. That node alerts the same dead letter again:

- suppressed, while the earlier delivery's subject cooldown is open;
- as a second alert, once that cooldown has ended or the delivery failed.

</details>

Applying versions 10, 13, 16 and 20 makes the running nodes wait. On a large table apply each of them when the load is low.

<details markdown="1">
<summary>What each schema version changes, and what waits while it is applied</summary>

- **Version 10** builds the index of `job_index` by job id. That blocks writes to `job_index` while it runs, so deletes and retention cleanup wait for it on the nodes of the release before that are still running.
- **Version 13** adds the `namespace` columns without rewriting any table. It also rebuilds the unique-key index and builds a claim index over every waiting job, and holds a lock on `jobs` while it does. Claims, renewals and finishes of running nodes wait until it commits, and long-running ones can lose their lease.
- **Version 15** adds each job's latest progress and its captured log's size and truncation mark as columns of `jobs`, with defaults, so no table is rewritten. It also adds the `job_log_lines` table.
- **Version 16** adds its columns without rewriting any table, but it runs in one transaction. The locks its `ALTER TABLE` statements take on `jobs`, `job_transitions`, `recurring_misses` and `nodes` are held until it commits, through every index it builds on them. Every read and write of those tables waits until then, the running nodes' claims, finishes, heartbeats and dashboard reads included, and long-running jobs can lose their lease.
- **Versions 17, 18 and 19** add the `api_keys`, `node_samples` and `launches` tables, one each, and change no other table.
- **Version 20** adds indexes of `jobs`, `job_transitions`, `nodes`, `recurring_jobs` and `api_keys` and changes no table. Building them blocks writes to `jobs` and `job_transitions` until they are built, and so every job created and every change of a job's state on the running nodes. It also briefly blocks the heartbeats and recurring job writes.

</details>

<details markdown="1">
<summary>Running this release on version 19, and what version 20's indexes cost</summary>

A node of this release also runs on version 19. Without the indexes of version 20:

- retention cleanup removes the same jobs but reads every finished job's history on each run, once a minute on every worker node;
- the dashboard's jobs list, dead letters and overview counts read the whole `jobs` table when a filter matches fewer jobs than a page;
- the dashboard's pages of nodes and recurring jobs read past the other namespaces' rows;
- the dashboard's page of API keys and the marking of expired keys read every key of the namespace.

The five new indexes of `jobs` are written on every job created and every change of a job's state, which adds to the cost of each claim and finish.

</details>

## SQLite

The SQLite store (`dotnet add package Bellhop.Sqlite --prerelease`, then `bellhop.UseSqlite(connectionString)`) is meant for development and small deployments that run a single node.

> **One node per file.** Pointing two nodes at one database file, as two processes or as two hosts in one process, is unsupported and its behaviour is undefined. Bellhop does not check for it. When you need more than one node, use PostgreSQL.

### The database file and its tables

- Bellhop keeps its tables in the file under a prefix, `bellhop_` by default, and touches nothing else in it. `UseSqlite(connectionString, options => options.TablePrefix = "jobs")` gives `jobs_` tables.
- The connection string names a database file, such as `Data Source=jobs.db`. Bellhop never logs the connection string.
- An in-memory database and a read-only connection string are refused when the store is created, since each connection would see a database of its own, or none it can write.

While `Bellhop:AutoMigrate` is on, its default, the node creates or upgrades the tables when it starts, inside a SQLite write transaction. It turns on write-ahead logging (WAL) for the file, so reads run beside the one writer. A file whose file system cannot keep WAL, such as some network shares, fails the migration.

To apply the tables by hand instead, turn `Bellhop:AutoMigrate` off and run the script from `BellhopSchema.GetScript(BellhopSchema.Sqlite, fromVersion)` with `sqlite3 -bail <file> < script.sql`.

### Clock, writes and polling

- The store's clock is the host's `TimeProvider`, since there is no database server to ask. A `FakeTimeProvider` registered in tests therefore drives every due time, lease and retention judgement.
- SQLite has one writer at a time, so the node's writes take turns.
- The store does not wake workers when work arrives: an idle node finds a new job at its next poll, within `PollInterval`.

### Creating a job in your own SQLite transaction

[Creating a job in your own transaction](concepts.md#enqueueing-inside-the-applications-transaction) works with a `SqliteTransaction` on the same file (`connection.BeginTransaction()`, which takes the write lock at once).

- While that transaction is open the node's own writes wait for it, up to the connection string's `Default Timeout` (30 seconds by default), then fail and are retried at the next poll. Keep such transactions short.
- A job id returned inside a transaction that rolls back names no job, and SQLite may give it to the next job created.

### Upgrading SQLite from an earlier release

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

## SQL Server

The SQL Server store (`dotnet add package Bellhop.SqlServer --prerelease`, then `bellhop.UseSqlServer(connectionString)`) runs on SQL Server 2019, 2022 and 2025, Azure SQL Database and Azure SQL Managed Instance. It talks to the server through Microsoft.Data.SqlClient, with no Entity Framework Core.

### Schema and migration

Bellhop keeps its tables in a schema of its own, `bellhop` by default, and nothing outside it. `UseSqlServer(connectionString, options => options.Schema = "jobs")` changes the name. The name is 1 to 128 lowercase letters, digits or underscores and is not one of SQL Server's own schemas.

While `Bellhop:AutoMigrate` is on, its default, the first node to start creates or upgrades the schema, under an application lock (`sp_getapplock`) so that nodes starting together migrate it once.

To have a DBA apply changes instead, turn it off and give them the script from `Bellhop.SqlServer.Schema.BellhopSchema.GetScript(BellhopSchema.SqlServer, fromVersion)`. Apply it with `sqlcmd -b -i <file>`, which stops at the first error. Each migration in it runs in its own transaction under the same lock.

### Server settings, claims and polling

- The database needs compatibility level 130 (SQL Server 2016) or later: the store reads JSON with `OPENJSON`.
- The store is correct with `READ_COMMITTED_SNAPSHOT` on, Azure SQL Database's default, or off, SQL Server's.
- A claim picks its job with the `UPDLOCK` and `READPAST` hints, so workers on many nodes skip a job another claim has locked instead of queueing behind it.
- SQL Server has no `LISTEN`/`NOTIFY`, so the store does not wake workers when work arrives: an idle node finds a new job at its next poll, within `PollInterval`.

### Waking nodes through Redis

With `bellhop.UseRedisNotifications(redisConnectionString)` from the Bellhop.Redis package (or a multiplexer of the application's), a write that makes work available publishes a wake-up on Redis, so idle nodes claim at once instead of at their next poll.

- SQL Server stays the only source of truth: Bellhop never reads or writes a key on Redis, only publishes and subscribes.
- A store call never waits for its publish or fails because of Redis.
- While Redis is down the nodes poll SQL Server at `PollInterval`, as without it. The host starts when Redis is unavailable.
- A job created in your own transaction publishes nothing, because Bellhop does not see your commit: the next poll finds it. An application that enqueues only inside its own transactions therefore gains nothing from this mode: its jobs are found at the next poll, within `PollInterval`, as without Redis.

[Notifications for SQL stores](redis-key-layout.md#notifications-for-sql-stores) in the Redis key layout lists the channels.

<details markdown="1">
<summary>Events logged when Redis is unavailable and when it returns</summary>

| Event | Id and level | Logged |
|---|---|---|
| `WakeupsNotSubscribed` | 4304, Warning | Once when the host starts while Redis is unavailable, not at every wait, until a subscription succeeds. |
| `WakeupsLost` | 4302, Warning | When the subscription is lost during an outage. |
| `WakeupsRestored` | 4303 | When the subscription returns. |
| `WakeupNotPublished` | 4330, Warning | At the first failed publish of an outage. |
| `WakeupsPublishedAgain` | 4331 | At the next publish that succeeds. |

</details>

### Deadlock retries

When SQL Server, or an application lock's wait, picks one of the store's reads or writes as a deadlock victim, the store runs it again, a few times at most, and logs `SqlServerDeadlockRetried` (4101, Warning). An occasional one under heavy contention is expected; a steady stream is worth reporting.

A job created in your own transaction is the exception: that error ends your transaction, and reaches you.

### Creating a job in your own SQL Server transaction

Creating a job in your own transaction works with a `SqlTransaction` on the store's database. One on another database is refused.

If another create wins the job's unique key while yours runs, the store rolls back only its own writes and answers with the duplicate. A call that fails otherwise, or is cancelled by its token or the command timeout, also rolls back to its own savepoint, so your transaction keeps no part of the job.

A session with `SET XACT_ABORT ON` changes both. When another create wins the unique key, that error dooms your transaction and the call fails with it. When a call is cancelled, SQL Server rolls back your whole transaction instead.

### Alert events and the rowversion counter

Alert events are read once every transaction that wrote before them has ended (`MIN_ACTIVE_ROWVERSION()`). A write transaction left open in the database therefore holds back the events after it until it ends: they are delayed, never lost.

<details markdown="1">
<summary>After the schema's rows are copied into another database</summary>

Copying the schema's rows into another database, such as a bacpac import, gives the new database a lower rowversion counter. Each rule is then logged once per node as `SqlServerNotificationEventPositionsAhead` (4102, Error), and the message says how to reset the rules' places.

A restore, a database copy or a failover keeps the counter and needs nothing.

</details>

### Upgrading SQL Server from an earlier release

With `Bellhop:AutoMigrate` off, apply the schema up to version 4 before you start a node of this release: the node refuses to start on an earlier version.

Building the indexes of version 5 blocks writes to `jobs` and `job_transitions`. On a large table apply it when the load is low.

<details markdown="1">
<summary>What versions 2 to 5 add, and nodes of the release before</summary>

- **Version 2** adds the dashboard's API keys.
- **Version 3** adds the node samples, which every running node writes every interval.
- **Version 4** adds the dashboard's launches.
- **Version 5** adds indexes of `jobs`, `job_transitions`, `nodes` and `api_keys` and changes no table.

A node of the release before keeps working on versions 2, 3 and 4, because it never reads or writes a key, a sample or a launch. It keeps working on version 5 too.

</details>

<details markdown="1">
<summary>Version 5's indexes: what they block, what is slower without them, what they cost</summary>

Building the indexes takes locks on `jobs` and `job_transitions` that block writes to them until they are built, and so every job created and every change of a job's state on the running nodes. It also briefly blocks the heartbeats.

A node of this release also runs on version 4. Without the indexes of version 5:

- retention cleanup removes the same jobs but reads every finished job's history on each run, once a minute on every worker node;
- the dashboard's jobs list, dead letters and overview counts read the whole `jobs` table when a filter matches fewer jobs than a page;
- the dashboard's page of nodes reads past the other namespaces' nodes;
- the dashboard's page of API keys and the marking of expired keys read every key of the namespace.

On every version the page of recurring jobs walks the table's primary key from its cursor and so reads past the other namespaces' recurring jobs, which code defines and so are few.

The five new indexes of `jobs` are written on every job created and every change of a job's state, which adds to the cost of each claim and finish.

</details>

## Sharing a store between applications

Applications that share one store each set `Bellhop:Namespace`, as [Namespaces](concepts.md#namespaces) on the concepts page describes.

### Upgrade every node first

Set an application's namespace only once every node of every application sharing the store runs this release. A node of an earlier release knows no namespaces: it claims, recovers and reads every namespace's jobs as if they were its own, and its dashboard shows them all.

A guard checks for such nodes: a node whose namespace is not `default` refuses to start while a node of an earlier release has sent a heartbeat within `NodeLostAfter`, and names it. A node of an earlier release records no namespace. The guard has limits:

- Only worker nodes send heartbeats, so a client-only node or a dashboard of an earlier release is not detected.
- The guard runs only when a node starts: a node of an earlier release started later is not refused.
- A `default` node starts beside a node of an earlier release, since that node counts as the default namespace's.

### Stores that keep namespaces

A node with a namespace refuses to start on a store that does not report it can keep namespaces. The in-memory, PostgreSQL, SQL Server, SQLite and Redis stores can. On SQLite one node still owns the file, so applications cannot share it.

### What stays shared

Every application on the store shares:

- queue pauses and concurrency limits;
- the maintenance pause;
- throttles;
- the notification lease and its rules;
- recurring job names.

Pausing queue `email` from one application's dashboard pauses it for every application. The store has one notification lease and one set of alert rules, so every application's dashboard shows the same ones.

### Moving an application into a namespace

Moving an application into a namespace starts it on an empty one: its jobs and recurring jobs stay in the namespace it left. Drain it first, or leave the application that already has data on `default` and give the newcomer the namespace.

### Reads that pass other namespaces' jobs

On PostgreSQL, SQL Server and SQLite a namespace is a column of the same tables.

- A sweep of one namespace (promotion, unroutable marking, the scheduling lag) reads past the due or waiting jobs of the others in the same index.
- When promotion looks for its next due job, it reads past the others' jobs that are due within the next `PollInterval`.

A namespace with a large backlog and no running node therefore slows the others' sweeps.

Retention cleanup likewise walks every namespace's finished jobs older than its cutoff, so it reads past the others' that a longer retention keeps or that no worker of theirs has removed.

Redis keeps each namespace's scheduled and retry jobs in sets of their own, so its promotion reads no other namespace's jobs.

## Next steps

- [The Redis store](redis.md): the supported servers, what the store can lose, and the durable servers.
- [Option reference](options.md): each store's options, and `Bellhop:AutoMigrate`.
- [Upgrading](upgrading/README.md): what an upgrade between releases needs.
- [Health checks](health-checks.md): what the readiness check reports while the store does not answer.
