# The SQL Server store

The SQL Server store keeps Bellhop's jobs in a SQL Server or Azure SQL database, in a schema of its own. This page covers setting it up, what it needs from the server, waking idle nodes through Redis, and upgrading from an earlier release.

## Setting up the store

Add the package and register the store:

```bash
dotnet add package Bellhop.SqlServer --prerelease
```

Then call `bellhop.UseSqlServer(connectionString)`. The store runs on SQL Server 2019, 2022 and 2025, Azure SQL Database and Azure SQL Managed Instance. It talks to the server through Microsoft.Data.SqlClient, with no Entity Framework Core.

## Schema and migration

Bellhop keeps its tables in a schema of its own, `bellhop` by default, and nothing outside it. `UseSqlServer(connectionString, options => options.Schema = "jobs")` changes the name. The name is 1 to 128 lowercase letters, digits or underscores and is not one of SQL Server's own schemas.

While `Bellhop:AutoMigrate` is on, its default, the first node to start creates or upgrades the schema, under an application lock (`sp_getapplock`) so that nodes starting together migrate it once.

To have a DBA apply changes instead, turn it off and give them the script from `Bellhop.SqlServer.Schema.BellhopSchema.GetScript(BellhopSchema.SqlServer, fromVersion)`. Apply it with `sqlcmd -b -i <file>`, which stops at the first error. Each migration in it runs in its own transaction under the same lock.

## Server settings, claims and polling

- The database needs compatibility level 130 (SQL Server 2016) or later: the store reads JSON with `OPENJSON`.
- The store is correct with `READ_COMMITTED_SNAPSHOT` on, Azure SQL Database's default, or off, SQL Server's.
- A claim picks its job with the `UPDLOCK` and `READPAST` hints, so workers on many nodes skip a job another claim has locked instead of queueing behind it.
- SQL Server has no `LISTEN`/`NOTIFY`, so the store does not wake workers when work arrives: an idle node finds a new job at its next poll, within `PollInterval`.

## Waking nodes through Redis

With `bellhop.UseRedisNotifications(redisConnectionString)` from the Bellhop.Redis package (or a multiplexer of the application's), a write that makes work available publishes a wake-up on Redis, so idle nodes claim at once instead of at their next poll.

- SQL Server stays the only source of truth: Bellhop never reads or writes a key on Redis, only publishes and subscribes.
- A store call never waits for its publish or fails because of Redis.
- While Redis is down the nodes poll SQL Server at `PollInterval`, as without it. The host starts when Redis is unavailable.
- A job created in your own transaction publishes nothing, because Bellhop does not see your commit: the next poll finds it. An application that enqueues only inside its own transactions therefore gains nothing from this mode: its jobs are found at the next poll, within `PollInterval`, as without Redis.

[Notifications for SQL stores](../redis-key-layout.md#notifications-for-sql-stores) in the Redis key layout lists the channels.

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

## Deadlock retries

When SQL Server, or an application lock's wait, picks one of the store's reads or writes as a deadlock victim, the store runs it again, a few times at most, and logs `SqlServerDeadlockRetried` (4101, Warning). An occasional one under heavy contention is expected; a steady stream is worth reporting.

A job created in your own transaction is the exception: that error ends your transaction, and reaches you.

## Creating a job in your own transaction

Creating a job in your own transaction works with a `SqlTransaction` on the store's database. One on another database is refused.

If another create wins the job's unique key while yours runs, the store rolls back only its own writes and answers with the duplicate. A call that fails otherwise, or is cancelled by its token or the command timeout, also rolls back to its own savepoint, so your transaction keeps no part of the job.

A session with `SET XACT_ABORT ON` changes both. When another create wins the unique key, that error dooms your transaction and the call fails with it. When a call is cancelled, SQL Server rolls back your whole transaction instead.

## Alert events and the rowversion counter

Alert events are read once every transaction that wrote before them has ended (`MIN_ACTIVE_ROWVERSION()`). A write transaction left open in the database therefore holds back the events after it until it ends: they are delayed, never lost.

<details markdown="1">
<summary>After the schema's rows are copied into another database</summary>

Copying the schema's rows into another database, such as a bacpac import, gives the new database a lower rowversion counter. Each rule is then logged once per node as `SqlServerNotificationEventPositionsAhead` (4102, Error), and the message says how to reset the rules' places.

A restore, a database copy or a failover keeps the counter and needs nothing.

</details>

## Upgrading from an earlier release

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

## Next steps

- [The PostgreSQL store](postgresql.md) and [the SQLite store](sqlite.md): the other stores that support transactional enqueue.
- [Sharing a store between applications](sharing-a-store.md): namespaces, and what applications on one store share.
- [Option reference](../options.md): each store's options, and `Bellhop:AutoMigrate`.
- [Upgrading](../upgrading/README.md): what an upgrade between releases needs.
- [Health checks](../health-checks.md): what the readiness check reports while the store does not answer.
