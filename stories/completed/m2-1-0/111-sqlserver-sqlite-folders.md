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

Status: done (2026-12-05)

### Layouts

- `src/Bellhop.SqlServer` (15 files):
  - `Hosting/` 1: BellhopSqlServerBuilderExtensions, still in `Bellhop` with the IDE0130 pragma.
  - `Schema/` 6: BellhopSchema, Migration, EmbeddedMigrations, SchemaName, DatabaseIdentity, AppLockResource.
  - `Storage/` 6: SqlServerJobStore, SqlServerAlertsStore, SqlServerRuleEvaluator, StoreSql, SqlCancellation, JsonText.
  - root 2: SqlServerStoreOptions, SqlServerLog.
- `src/Bellhop.Sqlite` (12 files):
  - `Hosting/` 1: BellhopSqliteBuilderExtensions, in `Bellhop` with the pragma.
  - `Schema/` 4: BellhopSchema, Migration, EmbeddedMigrations, TablePrefix.
  - `Storage/` 5: SqliteJobStore, SqliteAlertsStore, SqliteRuleEvaluator, SqliteStoreSql, SqliteJson.
  - root 2: SqliteStoreOptions, SqliteLog.
- In both, `Migrations/*.sql`, their LogicalNames (`Bellhop.SqlServer.Migrations.*`, `Bellhop.Sqlite.Migrations.*`) and the `BannedSymbols.SqlServer.txt` wiring are unchanged; the csprojs did not change.
- `tests/Bellhop.SqlServer.Tests` (68 flat files moved, TestSupport unchanged):
  - `Conformance/` 35: every `*Conformance*Tests.cs`, the four `*ConformanceReadCommittedSnapshotTests` with them.
  - `Schema/` 8: ApiKeyMigration, LaunchMigration, NodeSampleMigration, SchemaMigration, SchemaScript, SchemaCompatibility, FloorSchema, MigrationLock.
  - `Locking/` 9: AppLockDeadlock, LoneStatementDeadlock, StoreTransactionDeadlock, SuccessBurstDeadlock, DeadlockRetryStore, ClaimLockingStore, OccurrenceLockingStore, ProcessingCountLockingStore, StalledSuccessWrite.
  - `Performance/` 6: ClaimCost, PromotionCost, QueryPlanInspection, RecurringScale, BulkRoundTrip, RequestRecording.
  - `Storage/` 9: CleanupBatch, LeaseTokenStore, NodeSampleStore, NotificationEventPosition, TagSummaryStore, TaggedJobsRace, TransactionalEnqueueStore, UniqueKeyStore, DashboardApiKeyNode.
  - root 1: SqlServerHostTests. `TestSupport/` 20, unchanged.
- `tests/Bellhop.Sqlite.Tests` (35 flat files moved, Conformance and TestSupport unchanged):
  - `Schema/` 11: ApiKeyMigration, LaunchMigration, NodeSampleMigration, SchemaMigration, SchemaScript, SchemaCompatibility, SchemaVersion, FloorSchema, MigrationLock, MigrationLockJournalMode, TablePrefix.
  - `Performance/` 8: BulkRoundTrip, CancellationRequestPlan, ClaimCost, PromotionCost, DueRecurringQuery, HistoryFootprint, QueryIndexIsolation, QueryPlanInspection.
  - `Storage/` 14: BulkCreateStore, Capability, CleanupBatch, DashboardApiKeyNode, ManyNamesQuery, NodeSampleStore, NodeStopStore, NotificationTimeExtreme, RateLimitStore, StoreDisposal, TaggedJobsRace, TransactionalEnqueueStore, UniqueKeyStore, WriteLockWait.
  - root 2: SqliteHostTests, ConnectionStringTests. `Conformance/` 30 and `TestSupport/` 16, unchanged.
- Every move shows as a rename (86% to 99% similar). The src namespaces are per-file usings, as in the other stores. No `<Using>` item was added, so the TestSupport files that the acceptance apps and RedisNotifications.Tests compile carry their own usings with them.
- Two commits, one per store: they share no file, and each builds alone (the SQL Server one was built on its own in a scratch worktree).

### Decisions and judgement calls

1. **BellhopSchema moves to `Schema/`**, so its full names change (the owner's decision). The options classes and the builder extensions keep theirs.
2. **AppLockResource → `Schema/`**, beside the migrations. `BellhopSchema.GetScript` writes its migration resource into the script, and the store's other resources (controls, concurrency limits, launches, occurrences) are named from the schema the same way. This matches ST-110's AdvisoryLockKey, agreed with that story while both ran. It also keeps Schema/ from depending on Storage/.
3. **DatabaseIdentity → `Schema/`**, as the story lists it and as ST-110 placed PostgreSQL's. Only the job store uses it, so `Storage/` would also fit. Its one dependency on `Storage/` is a cref to `StoreSql.ReadDatabaseIdentity`.
4. **MigrationLockTests stays with the migrations in `Schema/`**, in both stores, as in ST-110. `Locking/` keeps the deadlock tests, AppLockDeadlockTests (the story's "app locks"), the locking-store tests and StalledSuccessWriteTests, which is about locks a stalled transaction holds.
5. **RequestRecordingTests → `Performance/`**, beside BulkRoundTripTests, which uses the request counter it checks. **BulkRoundTripTests → `Performance/`** in both stores: it counts the round trips of an enqueue.
6. **DashboardApiKeyNodeTests → `Storage/`**, since the story gives these projects no Dashboard folder. ManyNamesQueryTests (SQLite) also goes to `Storage/`: it checks which jobs a query lists, not what the query costs.
7. **The host tests stay at the roots:** SqlServerHostTests, and SqliteHostTests with ConnectionStringTests (both about `UseSqlite`). The story names no test folder for hosting. ST-110 gives PostgreSQL a `Hosting/` test folder for PostgresHostTests, so this is the one place the three stores' tests differ; ST-112 or a later story can align them.
8. **The IDE0130 pragma** now has the core's wording ("In the namespace it extends, so UseSqlServer needs no using."), which ST-110 uses too.
9. **TestSupport did not move.** Some helpers have only one user (MigrationBlocker, DeadlockVictim, RequestRecording, the Inventory* types). Moving them beside that user would change the files the acceptance harness and RedisNotifications.Tests list by path, for no gain in this story.

### What the move needed beyond namespace lines and usings

- **The new `Storage` namespaces hide `Bellhop.Storage` for partly qualified names** (the CS0118 trap of wave 1). SqlCancellation's cref `Storage.IJobStore` now says `Bellhop.Storage.IJobStore`, and SQL Server's TestSupport (TestDatabase, InventoryScope) says `Bellhop.Storage.StoreNamespace` where it said `Storage.StoreNamespace`. SqliteStoreOptions' default reads `Schema.TablePrefix.Default` where it read `Sqlite.TablePrefix.Default`. No other name was hidden.
- **The acceptance harness** (`tests/Bellhop.Acceptance.Tests/TestSupport/StoreSuite.cs`) copies SQL Server's conformance classes from `Conformance/`, still by `*Conformance*Tests.cs`, which also takes the four ReadCommittedSnapshot classes that sit there with the rest. Their namespace is now `Bellhop.SqlServer.Tests.Conformance`. The gate does not build this app; the run below did. SQLite's entry needed no change.
- No csproj changed: no linked file moved. `SchemaMigrationTests` and `SchemaCompatibilityTests` read `src/<store>/Migrations`, which did not move. No CI or `eng/` filter names a class of these projects.

### Public types (for ST-112's changelog)

| Old full name | New full name |
| --- | --- |
| `Bellhop.SqlServer.BellhopSchema` | `Bellhop.SqlServer.Schema.BellhopSchema` |
| `Bellhop.Sqlite.BellhopSchema` | `Bellhop.Sqlite.Schema.BellhopSchema` |
| `Bellhop.SqlServer.SqlServerStoreOptions`, `Bellhop.Sqlite.SqliteStoreOptions` | unchanged |
| `Bellhop.BellhopSqlServerBuilderExtensions`, `Bellhop.BellhopSqliteBuilderExtensions` | unchanged |

An application that calls `GetScript` needs `using Bellhop.SqlServer.Schema;` or `using Bellhop.Sqlite.Schema;`. The stores' "apply the migration script" message still says `BellhopSchema.GetScript(...) in the Bellhop.SqlServer package`, which is still true, so it did not change.

**Logger categories:** each store logs under its job store's full name, so `Bellhop.SqlServer.SqlServerJobStore` is now `Bellhop.SqlServer.Storage.SqlServerJobStore`, and `Bellhop.Sqlite.SqliteJobStore` is now `Bellhop.Sqlite.Storage.SqliteJobStore`. A filter on the old exact category stops matching it; one on the `Bellhop` or `Bellhop.SqlServer` prefix still matches. Event ids are unchanged. No test or doc names either category.

**Left for ST-112:** `docs/production.md` names `Bellhop.SqlServer.BellhopSchema.GetScript(...)` in its SQL Server section and `BellhopSchema.GetScript(BellhopSchema.Sqlite, ...)` without the using. No docs test compares that prose.

### Tests and runs

- `dotnet build Bellhop.slnx` (warnings as errors) is clean after each commit. The SQL Server commit was also built alone, in a scratch worktree: clean. The build compiles the docs snippets, samples and every project that links a SqlServer.Tests file, RedisNotifications.Tests included.
- The added usings were checked once with IDE0005 raised to a warning and doc files generated for the tests (a local build only). None of the added usings is unneeded and no cref is unresolved. The IDE0005 hits that exist (for example SqliteAlertsStore's `using Bellhop.Jobs;`) were there before this story and are left alone.
- Before the owner's instruction below, these runs finished:
  - `dotnet test --project tests/Bellhop.SqlServer.Tests` (Docker): 821 tests, 805 passed, 16 skipped.
  - `dotnet test --project tests/Bellhop.Sqlite.Tests`: 760 tests, 749 passed, 11 skipped, the same counts as ST-107's run.
  - `ConformanceSuiteFromPackagesTests.TheSuite_FromThePackedPackages_PassesOnTheStore`, run with `BELLHOP_ACCEPTANCE=1`, `BELLHOP_ACCEPTANCE_STORES=SqlServer,Sqlite` and the gate's Release pack in `BELLHOP_PACKAGES_DIR`: 2 of 2 passed. SQL Server ran 35 classes for 30 suites from `Bellhop.SqlServer.Tests.Conformance`, 556 tests: 552 passed, 4 skipped (capability checks). SQLite ran 30 classes, 498 tests: 496 passed, 2 skipped. This proves the harness finds the moved classes and that the packed-suite apps compile their TestSupport files with the new usings.
  - `ApiCompatibilityTests` with `BELLHOP_ACCEPTANCE=1`: the baseline comparison skips, as for ST-106 and ST-107. The build is 1.0.0 and the baseline 0.1.0, a new major, so breaking changes are allowed. The pack's package validation did not fail either. **So no test fails on the BellhopSchema move**, though the criteria expected one. Once the baseline moves past this story, the new names are the baseline's. The upgrade apps name no moved type and were not run.
- **The gate was stopped part-way, and the remaining test runs were skipped on the owner's instruction: move-only, build is the check.** In the stopped run (`artifacts/st111-gate.log`), these passed: audit, build, pack, and among the tests Sqlite, RedisNotifications (which links SqlServer.Tests' TestSupport), Docs, StaticState, Packaging, Acceptance (app runs skipped), Dashboard, Samples, EntityFrameworkCore and the rest.
  - SqlServer.Tests and PostgreSql.Tests show exit -1 only because the run was killed.
  - Four failures were in projects this story does not touch, while other worktrees' gates ran: Redis `SentinelFailoverTests` (Docker could not program the container's port), core `ConcurrencyLimitTests.ConfiguredLimit_OfThree…` and `ClaimAndRunTests.SuccessWriteThatKeepsFailing…`, and PostgreSql `MemoryFootprintTests`. Under the instruction they were not rerun alone.
- **Code review** (dotnet-code-reviewer, on the staged diff): no must-fix. The should-fixes asked for what these Notes now record: the public names, the logger categories, the StoreSuite change and the packed-suite run. Its notes agreed with decisions 2 to 7 and point to the host tests' folder (decision 7) as the one place the three stores' tests differ.

### Where to look hardest

- `tests/Bellhop.Acceptance.Tests/TestSupport/StoreSuite.cs`: the gate does not build the packed-suite apps. It was run once here, on SQL Server and SQLite.
- Merging with ST-110 and ST-109: neither touches these four projects, but both may edit `StoreSuite.cs` beside this story's SQL Server arm.
