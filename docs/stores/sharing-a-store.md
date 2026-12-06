# Sharing a store between applications

Applications that share one store each set `Bellhop:Namespace`, as [Namespaces](../concepts.md#namespaces) on the concepts page describes.

## Upgrade every node first

Set an application's namespace only once every node of every application sharing the store runs this release. A node of an earlier release knows no namespaces: it claims, recovers and reads every namespace's jobs as if they were its own, and its dashboard shows them all.

A guard checks for such nodes: a node whose namespace is not `default` refuses to start while a node of an earlier release has sent a heartbeat within `NodeLostAfter`, and names it. A node of an earlier release records no namespace. The guard has limits:

- Only worker nodes send heartbeats, so a client-only node or a dashboard of an earlier release is not detected.
- The guard runs only when a node starts: a node of an earlier release started later is not refused.
- A `default` node starts beside a node of an earlier release, since that node counts as the default namespace's.

## Stores that keep namespaces

A node with a namespace refuses to start on a store that does not report it can keep namespaces. The in-memory, PostgreSQL, SQL Server, SQLite and Redis stores can. On SQLite one node still owns the file, so applications cannot share it.

## What stays shared

Every application on the store shares:

- queue pauses and concurrency limits;
- the maintenance pause;
- throttles;
- the notification lease and its rules;
- recurring job names.

Pausing queue `email` from one application's dashboard pauses it for every application. The store has one notification lease and one set of alert rules, so every application's dashboard shows the same ones.

## Moving an application into a namespace

Moving an application into a namespace starts it on an empty one: its jobs and recurring jobs stay in the namespace it left. Drain it first, or leave the application that already has data on `default` and give the newcomer the namespace.

## Reads that pass other namespaces' jobs

On PostgreSQL, SQL Server and SQLite a namespace is a column of the same tables.

- A sweep of one namespace (promotion, unroutable marking, the scheduling lag) reads past the due or waiting jobs of the others in the same index.
- When promotion looks for its next due job, it reads past the others' jobs that are due within the next `PollInterval`.

A namespace with a large backlog and no running node therefore slows the others' sweeps.

Retention cleanup likewise walks every namespace's finished jobs older than its cutoff, so it reads past the others' that a longer retention keeps or that no worker of theirs has removed.

Redis keeps each namespace's scheduled and retry jobs in sets of their own, so its promotion reads no other namespace's jobs.

## Next steps

- [Namespaces](../concepts.md#namespaces): what a namespace separates.
- [The PostgreSQL store](postgresql.md), [the SQL Server store](sql-server.md) and [the Redis store](redis.md): the stores several applications can share.
- [Option reference](../options.md): `Bellhop:Namespace` and `NodeLostAfter`.
