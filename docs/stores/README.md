# Choosing a store

Bellhop keeps its jobs, schedules and recurring jobs in a store: PostgreSQL, SQL Server, SQLite or Redis. Each store is a package of its own and has a page of its own below.

| Store | Package | Nodes | Transactional enqueue | Wakes idle nodes |
|---|---|---|---|---|
| [PostgreSQL](postgresql.md) | Bellhop.PostgreSql | Many | Yes | `LISTEN`/`NOTIFY` |
| [SQL Server](sql-server.md) | Bellhop.SqlServer | Many | Yes | Polls, or [through Redis](sql-server.md#waking-nodes-through-redis) |
| [SQLite](sqlite.md) | Bellhop.Sqlite | One per file | Yes | Polls, or [through Redis](sql-server.md#waking-nodes-through-redis) |
| [Redis](redis.md) | Bellhop.Redis | Many | No | Its own [wake channels](../redis-key-layout.md#channels) |

Transactional enqueue creates a job inside your application's database transaction, as [enqueueing inside the application's transaction](../concepts.md#enqueueing-inside-the-applications-transaction) describes. A store that polls finds a new job at an idle node's next poll, within `PollInterval`.

## PostgreSQL

[The PostgreSQL store](postgresql.md) keeps its tables in a schema of its own. It covers the schema's migration and the role's permissions, the server settings, and upgrading from an earlier release.

## SQL Server

[The SQL Server store](sql-server.md) runs on SQL Server 2019, 2022 and 2025, Azure SQL Database and Azure SQL Managed Instance. It covers the schema's migration, the server settings, waking nodes through Redis, deadlock retries, and upgrading from an earlier release.

## SQLite

[The SQLite store](sqlite.md) is meant for development and small deployments that run a single node. It covers the database file, the clock, creating a job in your own SQLite transaction, and upgrading from an earlier release.

## Redis

[The Redis store](redis.md) is fast, and it is not a database: read what it can lose before you choose it for jobs you cannot afford to lose. [After a Redis reset](redis-reset.md) covers how a reset is detected and how to acknowledge it.

## Sharing a store

[Sharing a store between applications](sharing-a-store.md) covers namespaces: what applications on one store keep apart, what they share, and upgrading every node first.

## Next steps

- [Option reference](../options.md): each store's options, and `Bellhop:AutoMigrate`.
- [Redis key layout](../redis-key-layout.md): every key the Redis store writes, and its commands.
- [Proving a store with the conformance suite](../store-conformance.md): writing a store of your own.
