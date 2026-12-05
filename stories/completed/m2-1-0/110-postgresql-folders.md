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

Status: done (2026-12-05)

### Layout

- `src/Bellhop.PostgreSql` (14 files): root 2 (PostgreSqlStoreOptions, PostgreSqlLog), Hosting 1 (BellhopPostgresBuilderExtensions), Schema 6 (BellhopSchema, Migration, EmbeddedMigrations, SchemaName, DatabaseIdentity, AdvisoryLockKey), Storage 5 (PostgreSqlJobStore, PostgreSqlAlertsStore, PostgreSqlRuleEvaluator, StoreSql, WorkListener). `Migrations/` and the csproj, with its explicit `LogicalName`s, are untouched.
- `tests/Bellhop.PostgreSql.Tests` (135 flat files moved): Conformance 30, Jobs 24, Performance 16, Schema 15, Namespaces 10, Dashboard 7, Throttles 7, Hosting 6, Notifications 5, Recurring 5, Batches 3, Continuations 4, Tags 4; TestSupport 40 (was 41).
- One commit for src and tests together: the tests do not build against the moved src without their usings. Every move shows as a rename (R090 to R100).
- The src namespaces are per-file usings, not a project `<Using>`, because the TestSupport files are also compiled into the EF Core and RedisNotifications tests, where a project-wide using would not follow them.

### Judgement calls

- **AdvisoryLockKey → Schema.** Its Migration key serves the migrations and is written into BellhopSchema.GetScript's script; the other four keys (controls, concurrency limits, launches, occurrences) serve the job store. Either folder leaves one cross-reference. Agreed with ST-111, which puts SQL Server's AppLockResource in Schema/ too.
- **DatabaseIdentity → Schema**, as the story says, although only the job store uses it; its cref to StoreSql now needs `using Bellhop.PostgreSql.Storage;`. ST-111 does the same.
- **WorkListener → Storage**: the job store's LISTEN connection.
- **Conformance/ holds every class that derives a suite** (30), including the ten that add PostgreSQL-specific facts (BulkCreateStoreTests, ClaimByIdStoreTests, BatchStoreTests...), as the SQLite tests' Conformance/ does. No class outside it derives a suite.
- **NamespaceUpgradeTests and NamespaceDashboardTests → Namespaces**, beside the other namespace tests, rather than Schema/ or Dashboard/. CleanupBatchTests (retention cleanup) → Jobs. TagParameterizationTests → Tags. DashboardIdleLoadTests and OccurrenceVolumeTests → Performance (idle load, plans at volume).
- **Hosting/** has GettingStartedTests, PostgresHostTests, TwoInstanceTests and its fixtures, PostgreSqlStoreContractTests (the store is registered and reached through IJobStore only) and NodeSampleStoreTests (every node samples itself, workers prune; the core keeps its counterpart in Storage/, so Jobs/ would also do).
- **NamespaceApp left TestSupport for Namespaces/.** It used the Namespaces fixtures and only NamespaceHostTests and NamespaceOldNodeTests use it, so shared support no longer depends on a feature folder. Nothing links it. The other 40 TestSupport files stay, so every `<Compile Include="..\Bellhop.PostgreSql.Tests\TestSupport\…">` (EF Core, RedisNotifications) and the acceptance adapter copy (`DemoApps.PostgresAdapter`) keep their paths. The three copied adapter files are unchanged.
- BatchNodeTests imports `Bellhop.PostgreSql.Tests.Continuations` for the shared continuation fixtures.

### Changes beyond moves and usings

- The builder extensions' pragma now reads as the core's: `// In the namespace it extends, so UsePostgres needs no using.`
- **Hidden names (CS0234/CS0118), qualified rather than renamed:** inside `Bellhop.PostgreSql.*`, `Storage.StoreNamespace.Default` now binds to `Bellhop.PostgreSql.Storage`, so TestDatabase, InventoryScope and QueryPlan write `Bellhop.Storage.StoreNamespace.Default`. In `Bellhop.PostgreSql.Tests.Recurring`, the `using static PostgresOccurrences` helper `Recurring(...)` is hidden by the namespace, so three calls in OccurrenceStoreTests and StoppedOccurrenceStoreTests write `PostgresOccurrences.Recurring(...)`.
- EF Core tests' ShopNodes imports `Bellhop.PostgreSql.Storage` instead of `Bellhop.PostgreSql`, which it no longer needs.
- Paths read by tests did not move: `src/Bellhop.PostgreSql/Migrations` (AdditiveMigrationTests, SchemaCompatibilityTests) and the TestSupport adapter files. No csproj changed.

### Public types and logger categories (for ST-112)

| Old full name | New full name |
| --- | --- |
| `Bellhop.PostgreSql.BellhopSchema` | `Bellhop.PostgreSql.Schema.BellhopSchema` (the owner's decision) |
| `Bellhop.PostgreSql.PostgreSqlStoreOptions` | unchanged |
| `Bellhop.BellhopPostgresBuilderExtensions` | unchanged |

- **Logger category:** the job store logs under `Bellhop.PostgreSql.Storage.PostgreSqlJobStore` (was `Bellhop.PostgreSql.PostgreSqlJobStore`). A `Logging:LogLevel` entry for the exact old category stops matching; one for `Bellhop.PostgreSql` or `Bellhop` still matches. No test or doc names the old category. The event ids (4000s) are unchanged.
- The store's schema-version message still says "BellhopSchema.GetScript(...) in the Bellhop.PostgreSql package"; it now needs `using Bellhop.PostgreSql.Schema;`. Left as is: changing it is a behaviour change. `docs/production.md` names `BellhopSchema.GetScript` without a using; that prose is ST-112's. No docs snippet, sample or acceptance app names BellhopSchema.
- **API compatibility:** not run (see below). Per ST-106 and ST-107, `ApiCompatibilityTests` skips while the baseline is 0.1.0 and the build 1.0.0, so the rename is not expected to fail it.

### Tests and runs

- `dotnet build Bellhop.slnx`, warnings as errors: clean after the final change.
- Unnecessary usings were checked once with IDE0005 raised to a warning and doc files generated (local build only): none of the added usings is unneeded; the one superseded (`Bellhop.PostgreSql` in ShopNodes) was removed. Older unneeded usings in files that only moved (for example PostgreSqlRuleEvaluator's `using Bellhop.Storage;`) are left for a cleanup commit.
- Run before the owner's instruction: `dotnet test --project tests/Bellhop.PostgreSql.Tests`, 1,495 tests, 1,474 passed, 21 skipped, 0 failed (13 min, before NamespaceApp moved); after that move, `--filter-namespace "Bellhop.PostgreSql.Tests.Namespaces"` 31 of 31 passed. EF Core tests 15 of 15 passed.
- **Tests skipped on the owner's instruction: move-only, build is the check.** The gate was started and stopped before it finished; the acceptance conformance run on PostgreSQL (`ConformanceSuiteFromPackagesTests`) and the RedisNotifications tests (which link changed TestSupport files) were not run.
- Code review (dotnet-code-reviewer) on the staged diff: no must-fix. Its should-fix was these Notes. Its placement notes are recorded above; NamespaceApp moved on its suggestion.
