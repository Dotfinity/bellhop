# ST-137 — Remove the records of nodes long gone

**Milestone:** M2 · **Epic:** m2-1-0 · **Priority:** should · **Depends on:** ST-136 · **Kind:** fix

## Context

A worker node gets a new id at each process start and records its heartbeat under it. The PostgreSQL, SQL Server and
SQLite stores insert and update those records and never delete one, so `nodes` grows by a row for every worker process
that ever started. `GetNodesAsync` has no limit, and every worker reads it with each heartbeat pass and health check. Only
Redis lets records go: each heartbeat drops its namespace's records 31 days after their last heartbeat.

## Acceptance criteria

- On every store, a heartbeat removes the records of its namespace's nodes whose latest heartbeat is more than 31 days
  old, in a bounded batch, safely when many nodes send heartbeats at once.
- A record a reader may still need stays: a lost node's until every alert rule could report it, and a namespace's newest.
- `IJobStore` gains no member, and no table or index changes.
- The removal reads through an index, however many records the table holds.
- A conformance check proves the removal on all five stores.

## Notes

Status: done (2026-12-23)

- **Who reads node records, and how old a record each needs:**

  | Reader | Needs |
  |---|---|
  | `GetNodesAsync`: health check, namespace check at startup, `RecurringReconciler` | heartbeats within NodeLostAfter, 1 day at most |
  | Marking jobs unroutable | the same |
  | `GetSeenNodePageAsync`: overview, nodes page | the last 24 hours |
  | `GetLatestHeartbeatAsync`: the no-worker banner (dashboard REQ-341) | the namespace's newest record, whatever its age |
  | The lost-node alert (integrations REQ-404) | NodeLostAfter, which an evaluation may give as up to 30 days, and time for an evaluation to run |

- **31 days, as on Redis.** The specs name no age for the SQL stores. Redis already kept records for 30 days (the longest
  NodeLostAfter an evaluation takes) and a day more, so no store differs now. The age is one constant,
  `NodeRecord.KeptFor`. Redis's `StaleNodeAge` is another thing: it takes a node off the routing registry, not its record.
- **The heartbeat removes them, not `RetentionCleanupDuty`.** The contract gains no member, and the newest record needs no
  rule of its own: either the namespace has just sent a heartbeat, which is then the newest, or nothing is removed. A
  namespace with no worker keeps its last records, and they cannot grow. A failed removal fails the heartbeat with it; both
  are one transaction, tried again with the next heartbeat.
- **500 records a heartbeat,** so a table that grew for years shrinks over the first heartbeats after the upgrade.
- **SQL Server finds the records first and deletes them by key.** One delete straight from `nodes_by_heartbeat` locks a
  record's index entry before its row, a heartbeat the other way round. With it, `HeartbeatDeadlockTests` hit a deadlock
  within 5 rounds, with READ_COMMITTED_SNAPSHOT on and off; as written it runs 40 rounds without one. The plan test also
  turned down a first version whose `OR` over the two kinds of namespace scanned the index.
- **Rows read for a full batch** of 500, on the plan tests' store: PostgreSQL 1,116, SQL Server 1,000. SQLite runs 16,606
  steps. With nothing old, each reads next to nothing.
- The checks are in `NodeSampleConformance`, so a store outside this repository runs them without a new class. With the
  removal switched off they failed on the three SQL stores and passed on the other two. The in-memory store already passed
  because its removal was in place by then; before this story it kept every record too.
- **For a later merge of the node reads:** `GetNodesAsync` now returns at most the workers started in the last 31 days, plus
  those of a namespace with no worker. That is bounded by time, not by a count, so a limit would still need paging.

### Gate

The gate's steps ran with the SQL Server suites apart from the other integration suites: 27,004 tests, 23 failed, none of
them a check of node records. All unit and e2e tests passed. Run again, the PostgreSQL and SQL Server failures and one of
the two core ones passed. The other core failure and the Redis harness's check of times failed again, and both fail on the
parent commit too;
`stories/bugs-to-fix.md` has both.

### Follow-up: the no-worker banner on Redis

Fixed in a commit of its own (2026-12-23). `GetLatestHeartbeatAsync` read the routing registry and answered null once
StaleNodeAge (60 seconds) had passed. The banner (dashboard REQ-341) then showed after 1 minute instead of NodeLostAfter's
5, and said that no worker had ever connected. It now reads `node-heartbeats`, which every release has written and whose
newest entry only a newer heartbeat can remove. The new check in `NodeSampleConformance` failed on Redis before the fix.
`GetNodesAsync` still leaves such nodes out there: routing counts on it.
