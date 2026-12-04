# ST-111 — Give the SQL Server and SQLite stores and their tests feature folders

**Milestone:** M2 · **Epic:** m2-1-0 · **Priority:** must · **Depends on:** ST-106, ST-107, ST-108 · **Kind:** refactor

## Context

See ST-106 for the owner's 2026-12-05 decision. `src/Bellhop.SqlServer` (15 files) and `src/Bellhop.Sqlite` (12) are flat, and so are their tests (68 and 35 at the root). They take the same src shape as PostgreSQL in ST-110.

## Acceptance criteria

- Both src projects have these folders, each its own namespace:
  - `Hosting/`: the builder extensions, still in `Bellhop` with the IDE0130 pragma.
  - `Schema/`: the public BellhopSchema (record its new full name for ST-112), Migration, EmbeddedMigrations, SchemaName / TablePrefix, DatabaseIdentity, and the app lock resource if it serves migrations.
  - `Storage/`: the job store, alerts store, rule evaluator, store SQL and helpers (SqlCancellation, JsonText, SqliteJson…).
  - The root keeps the options class and the log catalogue.
  - `Migrations/` and the resource names are unchanged. `BannedSymbols.SqlServer.txt` stays wired.
- `tests/Bellhop.SqlServer.Tests` has `Conformance/`, `Schema/`, `Locking/` (deadlocks, app locks, locking stores), `Performance/` and `Storage/`.
- `tests/Bellhop.Sqlite.Tests` has `Schema/`, `Performance/` and `Storage/` (`Conformance/` exists already).
- Every csproj that links a moved file points at its new path. Tests that read files by repository path still find them.
- No behaviour changes. Each move shows as a rename. The SqlServer and Sqlite tests and the gate pass.
- Moving public types fails the API compatibility check against `BellhopReleaseBaseline`, and possibly the upgrade test that builds on the baseline packages. Don't suppress that and don't move the baseline: the merge to main moves it in its own `build:` commit right after this story. Record the failing tests in the Notes. Every other test must pass.

## Notes

Status: not started
