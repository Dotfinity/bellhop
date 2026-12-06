# The PostgreSQL store

The PostgreSQL store keeps Bellhop's jobs in a PostgreSQL database, in a schema of its own. This page covers setting it up, how its schema is migrated, what it needs from the server, and upgrading from an earlier release.

## Setting up the store

Add the package and register the store:

```bash
dotnet add package Bellhop.PostgreSql --prerelease
```

Then call `bellhop.UsePostgres(connectionString)`. The store keeps its tables in a schema of its own, `bellhop` by default, and nothing outside it. `UsePostgres(connectionString, options => options.Schema = "jobs")` changes the name.

## Schema, migration and permissions

While `Bellhop:AutoMigrate` is on, its default, the first node to start creates or upgrades the schema, under a lock so that nodes starting together migrate it once. To have a DBA apply changes instead, turn it off and give them the script from `BellhopSchema.GetScript(BellhopSchema.Postgres, fromVersion)`.

With `Bellhop:AutoMigrate` off, the nodes' role needs no more than:

- `USAGE` on the schema;
- `SELECT`, `INSERT`, `UPDATE` and `DELETE` on its tables;
- `USAGE` on its sequences, which give jobs their ids, enqueue order and lease tokens.

Migrating needs the right to create objects in the schema as well. Owning the schema gives that, and nothing on the database is needed beyond `CONNECT`, so the nodes' role needs no `CREATE` on the database. To run the nodes with such a role:

1. Have a DBA create the schema once, owned by the role, under the name the nodes use (`bellhop` unless `Schema` says otherwise):

   ```
   CREATE SCHEMA bellhop AUTHORIZATION app_role;
   ```

2. Start the nodes with `Bellhop:AutoMigrate` on, or apply the script from `BellhopSchema.GetScript` signed in as the role. Either creates and upgrades the tables inside the schema.

The first migration creates the schema only when it is missing, and creating it needs `CREATE` on the database.

## Connection and server settings

- The connection string comes from configuration, never from code: user secrets while you develop, your host's secret store or environment variables in production. Bellhop never logs it.
- Bellhop's SQL uses nothing newer than PostgreSQL 12, and it is tested on PostgreSQL 18.
- The store wakes idle nodes through `LISTEN`/`NOTIFY` on its own connection. `UseRedisNotifications` (Bellhop.Redis) adds wake-ups through Redis, as [Waking nodes through Redis](sql-server.md#waking-nodes-through-redis) describes. It is meant for stores without their own, but works here too.

Leave the database's `default_transaction_isolation` at `read committed`, PostgreSQL's default. A [continuation](../concepts.md#continuations-and-chains) is resolved by a second statement in its parent's write, which must see a continuation added while that write waited. Under `repeatable read` it would not, and the continuation would keep awaiting. A [batch](../concepts.md#batches) is moved the same way, by a statement that must see the other members that finished while its member's write waited for the batch.

## Upgrading from an earlier release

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

## Next steps

- [The SQL Server store](sql-server.md) and [the SQLite store](sqlite.md): the other stores that support transactional enqueue.
- [Sharing a store between applications](sharing-a-store.md): namespaces, and what applications on one store share.
- [Option reference](../options.md): each store's options, and `Bellhop:AutoMigrate`.
- [Upgrading](../upgrading/README.md): what an upgrade between releases needs.
- [Health checks](../health-checks.md): what the readiness check reports while the store does not answer.
