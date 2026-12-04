# ST-110 — Give the PostgreSQL store and its tests feature folders

**Milestone:** M2 · **Epic:** m2-1-0 · **Priority:** must · **Depends on:** ST-106, ST-107, ST-108 · **Kind:** refactor

## Context

See ST-106 for the owner's 2026-12-05 decision. `src/Bellhop.PostgreSql` has 14 files at its root and `tests/Bellhop.PostgreSql.Tests` has 135. ST-111 gives SQL Server and SQLite the same src shape, so the three SQL stores read alike.

## Acceptance criteria

- `src/Bellhop.PostgreSql` has these folders, each its own namespace:
  - `Hosting/`: the builder extensions, still in `Bellhop` with the IDE0130 pragma.
  - `Schema/`: BellhopSchema (public, so `Bellhop.PostgreSql.Schema.BellhopSchema`; record it for ST-112), Migration, EmbeddedMigrations, SchemaName, DatabaseIdentity, and the advisory lock key if it serves migrations.
  - `Storage/`: the job store, alerts store, rule evaluator, StoreSql and their helpers.
  - The root keeps PostgreSqlStoreOptions and PostgreSqlLog.
  - `Migrations/` (the .sql files) and its resource names are unchanged.
- `tests/Bellhop.PostgreSql.Tests` has `Conformance/`, `Schema/` (migrations, schema scripts, floor, compatibility, upgrade), `Jobs/`, `Batches/`, `Continuations/`, `Namespaces/`, `Notifications/`, `Recurring/`, `Tags/`, `Throttles/`, `Dashboard/`, `Performance/` (cost, throughput, idle, footprint, plans, scale) and `Hosting/`. `TestSupport/` stays.
- Every csproj that links a moved file points at its new path. Tests that read files by repository path still find them.
- No behaviour changes. Each move shows as a rename. The PostgreSql tests and the gate pass.
- Moving public types fails the API compatibility check against `BellhopReleaseBaseline`, and possibly the upgrade test that builds on the baseline packages. Don't suppress that and don't move the baseline: the merge to main moves it in its own `build:` commit right after this story. Record the failing tests in the Notes. Every other test must pass.

## Notes

Status: not started
