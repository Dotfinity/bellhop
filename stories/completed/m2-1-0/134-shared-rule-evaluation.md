# ST-134 — Share the SQL stores' rule evaluation flow

**Milestone:** M2 · **Epic:** m2-1-0 · **Priority:** could · **Depends on:** ST-133 · **Kind:** refactor

## Context

The three SQL stores each hold a copy of the flow that evaluates an alert rule. Only the SQL and parameters differ. The
transaction stays: a crash between a mark and its delivery would lose an alert, and a node that lost its lease could
alert twice.

## Acceptance criteria

- One internal type holds the flow; each store supplies its SQL, parameters and transaction.
- SQL text, statement order and lock order are unchanged.
- If the result is not clearly smaller and easier to read, the change is dropped and Notes say why.

## Notes

Status: done (2026-12-21), with the change dropped: the three evaluators stay as they are.

- **What was tried.** An internal abstract `RuleEvaluator<TScope, TPosition>` in `src/Bellhop/Storage` with the whole
  flow: the evaluation itself, firing events, lost nodes and conditions, the marks, and the rate counting's page loop.
  The scope was opaque to it, so it knew nothing of transactions. Each store overrode 14 steps: read, start and save the
  version; read events, lost nodes, marks and a condition's subjects; save the marks; start, count and prune the rates;
  two log calls; and the delivery decision. All three stores were converted and built without warnings. The tests were
  not run on it, since the numbers already decided.
- **What it measured.**

  | | Before | After |
  |---|---|---|
  | Lines, evaluators and shared type | 2,279 | 2,076 (-203, 9%) |
  | Of those, neither blank nor comment | 1,746 | 1,608 (-138, 8%) |
  | The flow only, without the constructors' SQL and the class remarks | 1,194 | 1,022 (-172, 14%) |
  | The shared type | none | 256 lines |
  | Async methods with a body that make up one store's flow, text-reading helpers aside | 10 to 12 in one file | 18 or 19 in two files |

- **Why it was dropped.** Most of each file is SQL, and most of the rest is parameters and row reading, which stay per
  store. Following one store's evaluation meant going back and forth between the shared flow and its overrides, where it
  now reads top to bottom in one file beside its SQL. That is a poor trade for 9% fewer lines.
- **A smaller share would not help** (judged, not built). Sharing only the steps after the reads (firing once per event, the lost-node
  position, the rate loop) needs most of the same overrides for fewer lines saved.
- **Differences between the stores**, found in the comparison and left alone:
  - `Started`: PostgreSQL and SQL Server insert the version only if it is absent and report whether they did. SQLite
    inserts plainly and always reports true; a duplicate would fail on the unique key, which its single writer rules out.
  - Positions: PostgreSQL and SQL Server use (transaction position, id) with a horizon and log a position ahead of it.
    SQLite uses the id alone and has neither.
  - RecurringLate's starts are read from the jobs on PostgreSQL and SQLite, and from the occurrences on SQL Server, so
    there a start whose job is no longer stored is not read.
  - Durations are whole microseconds on PostgreSQL, ticks on the other two, so PostgreSQL drops a fraction of a
    microsecond.
  - A threshold the trigger does not read is NaN on PostgreSQL and -1 on the other two.
  - A page of failure rates is one statement on PostgreSQL, one batch on SQL Server, and several statements on SQLite.
