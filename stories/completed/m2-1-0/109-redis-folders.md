# ST-109 — Give the Redis store and its tests feature folders

**Milestone:** M2 · **Epic:** m2-1-0 · **Priority:** must · **Depends on:** ST-106, ST-107, ST-108 · **Kind:** refactor

## Context

See ST-106 for the owner's 2026-12-05 decision. `src/Bellhop.Redis` has 71 files at its root, 27 of them partials of RedisJobStore. `tests/Bellhop.Redis.Tests` has 131 at its root.

## Acceptance criteria

- `src/Bellhop.Redis` has these folders, each its own namespace:
  - `Hosting/`: BellhopRedisBuilderExtensions, still in `Bellhop` with the IDE0130 pragma.
  - `Storage/`: RedisJobStore with all its partials, together, plus the record and field types.
  - `Keys/`: key layout, prefix and layout migrations.
  - `Scripts/`: the C# script types, beside the .lua files already there.
  - `Server/`: connection, detection, probing, readiness, time offset.
  - `Reset/`: generation, reconciling state, resolution plan, store state.
  - `Notifications/`: notification records, notifying store, wake publisher, wakeups.
  - The root keeps RedisStoreOptions, RedisNotificationOptions and RedisLog.
- The embedded script resource names (`Bellhop.Redis.Scripts.*`, `Bellhop.Redis.ScriptParts.*`) are unchanged.
- `tests/Bellhop.Redis.Tests` has `Conformance/` (every \*ConformanceTests), folders that mirror src (`Storage/`, `Keys/`, `Scripts/`, `Server/`, `Reset/`, `Notifications/`), `Performance/` (cost, footprint, scale) and `Dashboard/`. `TestSupport/` stays.
- Every csproj that links a moved file points at its new path.
- No behaviour changes. Strings that hold a moved type's full name are updated. Each move shows as a rename. The Redis and RedisNotifications tests and the gate pass.

## Notes

Status: done (2026-12-05)

No public type moved: `RedisStoreOptions` and `RedisNotificationOptions` stay in `Bellhop.Redis`, and `BellhopRedisBuilderExtensions` stays in `Bellhop`. ST-112 has two logger categories to list from this story and no type renames.

### Layout

- `src/Bellhop.Redis` (70 files moved or kept):
  - root 3: RedisStoreOptions, RedisNotificationOptions, RedisLog;
  - `Hosting/` 1: BellhopRedisBuilderExtensions, in `Bellhop`. It keeps its existing pragma (`// In the namespace of the builder it extends, so UseRedis needs no using.`), worded like the other stores' extensions;
  - `Storage/` 42: RedisJobStore and its 28 partials, plus the record and field types: RedisJobRecord, RedisRecurringRecord, RedisOccurrences, RedisHistory, RedisJobFields, ControlFields, NodeFields, AlertLogs, RedisText, RedisJobIds, ReadyLists, RedisRun, RedisRuns;
  - `Keys/` 4: RedisKeys, RedisKeyPrefix, LayoutMigration, LayoutMigrations;
  - `Scripts/` 3 C# files (RedisScript, RedisScripts, ScriptCall), beside the 39 `.lua` files and `Parts/`;
  - `Server/` 7: RedisConnection, DetectedServer, RedisFamily, RedisInfo, RedisServerProbe, RedisReadiness, RedisTimeOffset;
  - `Reset/` 7: RedisGeneration, RedisGenerationRead, RedisGenerationStamp, IReconcilingState, ResolutionPlan, RedisStoreState, RedisResetRecord;
  - `Notifications/` 4: RedisNotificationRecords, RedisNotifyingJobStore, RedisWakePublisher, RedisWakeups.
- `tests/Bellhop.Redis.Tests` (130 files): Conformance 30, Storage 14, Keys 8, Scripts 7, Server 22, Reset 23, Notifications 12, Performance 6, Dashboard 7, root 2 (RegistrationTests, WorkerHostTests). `TestSupport/` (67) did not move.
- The csproj and its embedded resources are unchanged: the `Scripts\*.lua` globs and the `Bellhop.Redis.Scripts.*` and `Bellhop.Redis.ScriptParts.*` names stay as they were. ScriptRulesTests checks those names against the scripts the store runs.
- Source namespaces are imported with per-file usings, as in ST-106. The TestSupport files are compiled into RedisNotifications.Tests and the ConformanceRedis app, so each carries its own.
- One commit for src and tests together: the tests do not build against the moved src without their usings. Every move shows as a rename (92 to 99%).

### Judgement calls

- **RedisText → Storage.** It encodes key parts, packed fields and numbers, and almost every folder uses it. It sits with the field types it encodes, so Keys, Reset, Scripts and Notifications each import `Storage`.
- **AlertLogs → Storage.** These are the names that alert-event keys end with. Only RedisJobStore's partials use them, like ControlFields and NodeFields.
- **RedisRun and RedisRuns → Storage.** They are the store's memory of the runs it claimed, used only by RedisJobStore. RedisRunsTests sits in Tests/Storage beside them.
- **RedisResetRecord → Reset**, not Storage. It is the reset record that reset-record.lua reads, and it belongs with the generation.
- **Tests/Dashboard** has the store's dashboard features: API key, launch and node sample records, DashboardApiKeyNodeTests, JobListReadTests, SeenNodeReadTests and TagSummaryCursorTests. DashboardReadCostTests is in Performance, as the criteria put cost there.
- **NodeSampleStoreTests → Storage**, not Dashboard. It tests the core sampler's writes and pruning on the store. ST-111 puts the same test in Storage, so this follows ST-111 (the review's point).
- **Tests/Performance**: ClaimCost, DashboardReadCost, MemoryFootprint, RecurringScale, InventoryCommand (a million-job store) and BulkRoundTrip (round trips per bulk call).
- **Tests/Notifications** has the wake-up tests and the alert-rule ones: DigestPacking, NamespaceRegistry and ThrottleStarvationRead. This matches src Notifications, which holds RedisNotificationRecords. The alert evaluation code itself is in `RedisJobStore.Alerts.cs` (Storage).
- **Tests/Scripts** also has CommandRecordingTests and CommandRecordingChecksTests: the MONITOR command and script rules every test checks. RedisEightCommandTests is there too: the command baseline.
- **Tests/Server** also has AclGrantsTests (the server user's grants), TransitionFaultTests (connections dropped around script calls) and RedisTargetTests (the server and topology a run targets).
- **Tests/Reset** also has LayoutRestoreTests (the layout record restored after a flush) and the run-recreation tests (RunOutcomeRecord, RunOutcomeWarning, RunRecreation), which handle a run whose record a reset erased.
- **RegistrationTests and WorkerHostTests stay at the test root.** They test UseRedis registration and the host as an application builds it, and the criteria list no test `Hosting/` folder. ST-112 can align this with ST-106's `Hosting/` if wanted.
- **Cross-folder helpers stay where they are.** Server/SentinelFailoverWorkTests uses JobHold, HeldJob and HeldJobHandler from Reset/ReconcilingHostTests. Reset/ReconcilingHealthTests uses `ServerDetectionTests.IsInfo`. Each now imports the other folder's namespace. Moving the helpers to TestSupport would change content, so it is left for later.

### Changes beyond moves and usings

- **A cref.** `RedisJobFields` named `Storage.AttemptDetachment`, which now binds to `Bellhop.Redis.Storage` (CS1574). It now names `Bellhop.Storage.AttemptDetachment`. No other name was hidden.
- **The transactional-enqueue refusal** names the store by `GetType().FullName`, so it now reads "The store Bellhop.Redis.Storage.RedisJobStore does not support transactional enqueue…". RedisStoreContractTests and CapabilityTests expect the new name; no doc quotes it.
- **ScriptRulesTests** checked that `src/Bellhop.Redis/Scripts` holds only `.lua` files. As the criteria put the C# script types there, it now allows `.cs` too. Every `.lua` file must still be an embedded script.
- **`tests/Bellhop.Acceptance.Tests/TestSupport/StoreSuite.cs`, Redis arm only**: class folder `Conformance`, pattern `*.cs`, namespace `Bellhop.Redis.Tests.Conformance`, as the SQLite arm does. The 23 TestSupport files it copies did not move. The gate does not catch a mistake here, so the acceptance run below checks it.
- **Usings removed:** `using Bellhop.Redis;` in RedisNotifications.Tests' ConformanceWiringTests, whose only Redis type moved to `Notifications`. The added usings were checked once with IDE0005 raised to a warning and doc files generated (a local build only). The two this showed as unneeded were dropped. Unneeded usings that were there before the move were left alone.
- **ST-112's story** now takes its input from ST-109's Notes too, for the logger categories.

### Logger categories (for ST-112's changelog)

| Old | New |
|---|---|
| `Bellhop.Redis.RedisJobStore` | `Bellhop.Redis.Storage.RedisJobStore` |
| `Bellhop.Redis.RedisNotifyingJobStore` | `Bellhop.Redis.Notifications.RedisNotifyingJobStore` |

Both are `CreateLogger<T>()`, as in the other stores. A filter on the `Bellhop.Redis` or `Bellhop` prefix still matches them, and no test, doc or app names either. RedisLog has no category of its own: its methods take the logger they are given.

### Tests and runs

- `dotnet build Bellhop.slnx`, warnings as errors: passed with no warnings.
- `dotnet test --project tests/Bellhop.Redis.Tests` (Docker): 1,981 tests, 1,968 passed, 10 skipped, 3 failed. The three failures were the ones the move caused (ScriptRulesTests' `.lua`-only check and the two refusal messages). After the fixes, those three classes passed 155 of 155, and NodeSampleStoreTests passed 4 of 4 in its new folder.
- `dotnet test --project tests/Bellhop.RedisNotifications.Tests`: 1,008 tests, 1,004 passed, 4 skipped.
- **Acceptance run on the packed packages** (`BELLHOP_ACCEPTANCE=1`, `BELLHOP_ACCEPTANCE_STORES=Redis`, `BELLHOP_PACKAGES_DIR` set to a Release pack, `--filter-method "*.ConformanceSuiteFromPackagesTests.TheSuite_FromThePackedPackages_PassesOnTheStore"`): passed. The ConformanceRedis app built from `Conformance/` and ran 498 tests in `Bellhop.Redis.Tests.Conformance`: 495 passed and 3 skipped, the capability checks that do not apply to Redis (records in `artifacts/acceptance/conformance-suite-redis`).
- Code review (dotnet-code-reviewer) of the staged diff found no must-fix. Its points were the Notes and ST-112's input list (done above) and NodeSampleStoreTests' folder (moved). The other folder points are recorded above as judgement calls.
- **Gate: not run to the end.** It was stopped part way, during its test step, on the owner's instruction: this is a move only, so a clean build is the check, and the unit and acceptance runs above had already finished. The final `dotnet build Bellhop.slnx` at the refactor commit passed with no warnings.
