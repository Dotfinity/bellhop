# ST-125 — Simplification review, tier 2: SQL store extractions

**Milestone:** M2 · **Epic:** m2-1-0 · **Priority:** could · **Depends on:** ST-124 · **Kind:** refactor

## Context

Tier 2 of the simplification review (2026-12-08, not committed; tier 1 was ST-124). The three SQL stores copy the same
id, argument and parameter checks, JSON helpers, row mappers, recurring-occurrence records and migration loading. The
core already hosts shared store rules (`ContinuationRules`, `StoreText`, `StorePages`) and grants the stores
InternalsVisibleTo, so the copies move into `internal static` helpers in `src/Bellhop/Storage/`. Every item uses the
review's adjusted proposal as re-checked against `a36fc441`. None changes public API, persisted formats, event ids or
tested messages.

## Acceptance criteria

- sql-stores-2: `StoreArguments` (`RequireQueue`, `RequireThrottleKey`, `ValidateEntry`, `RequireParameters`, `LeasePastLatestTime`) serves the PostgreSQL, SQL Server, SQLite and in-memory stores, and Redis for parameters; `SqlStoreIds` holds the SQL stores' id parsing and formatting; `StopReason` and `ToResolved` have one core copy each.
- sql-stores-3: one core `StoreJson` replaces SQL Server's `JsonText`, `SqliteJson` and PostgreSQL's `ReadStringMap`; each store keeps its encoder and its bulk writers.
- sql-stores-1: the synchronous row mappers are shared in `StoreRows` over `DbDataReader`, with a static-abstract dialect struct per store; `ReadMiss`, the inline waiting-occurrence mapper and the async read helpers stay per store.
- sql-stores-5: `OpenOccurrence` (with `IsInTheWay`) and the `Occurrence(...)` factory have one core copy.
- sql-stores-7: the stores read their embedded migrations through one shared helper; `After` and `ExpectedVersion` stay per store.
- New helpers have unit tests; the conformance suites of all three stores pass. Build, tests and the gate pass.

## Notes

Status: not started.
