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

Status: done (2026-12-13).

- About 670 production lines fewer across the core and the three SQL stores (1,870 removed, 1,200 added), plus unit
  tests for every new helper.
- sql-stores-2: `StoreArguments`, `SqlStoreIds`, `RecurringRules.StopReason` and `ContinuationRules.ToResolved` replace
  the per-store copies. SQLite keeps `RequireLeaseFits` (its alerts store calls it), now throwing
  `StoreArguments.LeasePastLatestTime`. `SqlStoreIds` keeps its length as a private const: nothing outside needs it.
  The PostgreSQL store's parameter split and the in-memory copy now validate first and then build, where they did both
  in one pass; the first bad pair found and its message are the same.
- sql-stores-3: `StoreJson` is a small sealed class rather than a static one, against the plan's "internal static"
  rule: the encoder and the store name in the null error differ per store, so each store holds one instance
  (`SqlServerJobStore.Json`, `SqliteJobStore.Json`, and a private one in `PgRows`). Passing the encoder at about 80
  write call sites would have been noisier and easy to get wrong. The readers that cannot fail (`ReadStrings`,
  `ReadNumbers`) and the `Utf8JsonWriter` overloads are static. Behaviour note: SQL Server's and PostgreSQL's readers
  used `!` on a null where the store writes none; they now throw the same "holds a null where the store writes none"
  error SQLite always did (a hand-edited row only). The SQL Server test callers of `JsonText` moved to
  `SqlServerJobStore.Json`.
- sql-stores-1: `StoreRows` holds the sixteen synchronous mappers over `DbDataReader`, with the static-abstract
  `IStoreRows` implemented by `PgRows`, `SqlServerRows` and `SqliteRows`. The plan's `OptionalTime` became a shared
  helper over `Time`, and a `Map` hook was added for the string maps (each store reads them through its own
  `StoreJson`). The log level reads with `GetInt16` on SQLite as well, which reads its INTEGER column as before, so no
  extra hook. SQL Server's and SQLite's required `ReadTime` stay (their alerts stores, rule evaluators and inline
  mappers use them) and forward to the dialect; PostgreSQL's nullable `ReadTime` stays as it was. `ReadMiss`, the
  waiting occurrence's inline mapper and every async read helper stay per store.
- sql-stores-5 (narrow): `OpenOccurrence` with `IsInTheWay` and `RecurringRules.Occurrence` are shared. The pure overlap
  decision was left out: the shareable part is two boolean tests and a ternary interleaved with dialect calls, and the
  in-memory store reaches the same answers through its own job lookup, so it would not have read cleanly.
- sql-stores-7 (narrow): only the embedded-resource read is shared, as `EmbeddedResources.ReadMigration`, keeping the
  "is missing" message and `ReplaceLineEndings("\n")`. `After`, `ExpectedVersion`, `Migration`, its guard and the
  `GetScript` checks stay per store.
- Verified per commit: build, the new unit tests, and filtered conformance classes on PostgreSQL, SQL Server and SQLite
  (sql-stores-2 also on the in-memory and Redis stores).
- Gate: one run, 93 failures, none in code this story touches; each failing class passed on a filtered rerun. 84 were
  Redis `LuaCompileTests`: the Docker build of the Lua compiler image could not reach the Alpine package mirror. The
  rest were timing under the load of four parallel story runs: PostgreSQL `ThrottleRaceTests` and `ClaimCostTests`
  (known flaky), `RequeueAndDeleteStoreTests` and `BatchRemovalRaceTests` races, SQL Server `RequestRecordingTests`, and
  on net10.0 only the core's `ClaimAndRunTests` lease timing and three webhook channel tests that hit their 30 s
  timeout.
