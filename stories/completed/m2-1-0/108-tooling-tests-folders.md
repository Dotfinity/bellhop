# ST-108 — Give the packaging, acceptance and testing-package tests feature folders

**Milestone:** M2 · **Epic:** m2-1-0 · **Priority:** must · **Depends on:** ST-103 · **Kind:** refactor

## Context

See ST-106 for the owner's 2026-12-05 decision. `tests/Bellhop.Packaging.Tests` has 32 files at its root, and other projects link several of them. `tests/Bellhop.Testing.Tests` has 15. `tests/Bellhop.Acceptance.Tests` has 12 at its root and a folder named after a milestone (`M2/`, with `Apps/M2`, `M2Cluster` and `M2Node`), which means nothing to someone reading the public repository.

## Acceptance criteria

- `tests/Bellhop.Packaging.Tests` has these folders, each its own namespace:
  - `Packages/`: nuspec, package info, package rules, shipped packages, consumer apps
  - `PublicApi/`: public type reader, release baseline, package validation silencing, enum rules
  - `Deprecation/`, `Dependencies/`, `Schema/`
  - `TestSupport/`: Repository, PackedPackages and other shared helpers

  Every project that links one of these files (`Include="..\Bellhop.Packaging.Tests\…"`) points at its new path.
- `tests/Bellhop.Acceptance.Tests`'s root tests move into `Compatibility/` (API, host, mixed version, upgrade), `Resilience/` (clock skew, node killed, simultaneous start, store down at startup) and `Setup/` (minimal setup, getting started, conformance from packages, dashboard run).
- A separate commit renames the M2 suite: `M2/` → `Scenarios/`, `Apps/M2` → `Apps/Scenarios`, `M2Cluster` → `ScenarioCluster`, `M2Node` → `ScenarioNode`, and their docs and comments. It renames the app project only if nothing outside the test project names it. Trait values (`Req`) don't change.
- `tests/Bellhop.Testing.Tests` has `Inline/` for the inline-execution tests and `TestSupport/` for its helpers.
- `.github/workflows` and `eng/*.sh` name no moved namespace or class, or are updated.
- No behaviour changes. Each move shows as a rename. The moved projects' tests and the gate pass.

## Notes

Status: done (2026-12-05)

Test-only: no type under `src/` moved, so no public namespace changed and ST-112 has nothing of this story to list.

### Layouts

- `tests/Bellhop.Packaging.Tests` (namespaces `Bellhop.Packaging.Tests.<Folder>`):
  - `Packages/`: AnalyzerPackageTests, ConsumerApplication, CorePackageConsumerTests, Nuspec, PackageDependency, PackageInfo, PackageRules, PackageRulesTests, ShippedPackagesTests
  - `PublicApi/`: EnumRulesTests, PackageValidationSilencing(Tests), PublicType, PublicTypeReader(Tests), ReleaseBaseline(Tests)
  - `Deprecation/`: Deprecation, DeprecationFixtures, DeprecationReader, DeprecationRules(Tests), DeprecationWarningTests
  - `Dependencies/`: DependencyAudit(Tests), ResolvedPackage, RuntimeDependencies
  - `Schema/`: SchemaCompatibility(Tests)
  - `TestSupport/`: Repository, PackedPackages
  - root: TimeSourceRulesTests
- `tests/Bellhop.Acceptance.Tests`: `Compatibility/` (ApiCompatibility, HostCompatibility, MixedVersion, Upgrade), `Resilience/` (ClockSkew, NodeKilledMidJob, SimultaneousStart, StoreDownAtStartup), `Setup/` (MinimalSetup, GettingStartedFromNewWeb, ConformanceSuiteFromPackages, DashboardRun), `Scenarios/` (was `M2/`), `TestSupport/`, `Apps/`.
- `tests/Bellhop.Testing.Tests`: `Inline/` (the five Inline*Tests, InlineProperties, InlineHarness), `TestSupport/` (RecordingEmailSender, RecordingLoggerFactory, Script, TestJobs), root: CancelledRunTests, FakeTimeTests, HarnessTests, NamespaceHarnessTests.

### The scenario rename (second commit)

| Old | New |
|---|---|
| `M2/`, `Bellhop.Acceptance.Tests.M2` | `Scenarios/`, `Bellhop.Acceptance.Tests.Scenarios` |
| `Apps/M2`, `AcceptanceM2.csproj`, namespace and logger category prefix `AcceptanceM2` | `Apps/Scenarios`, `AcceptanceScenarios.csproj`, `AcceptanceScenarios` |
| `M2Commands`, `M2Jobs` (app) | `ScenarioCommands`, `ScenarioJobs` |
| `M2Cluster`, `M2Node`, `M2Store`, `M2Stores`, `M2Roles`, `M2DashboardRun`, `M2Job`, `M2Recurring`, `M2CapturedLine`, `M2CapturedLog` | `Scenario…` |
| `M2Runs()`, `DemoApps.M2`, `GetM2Async`, `BuildM2Async` | `ScenarioRuns()`, `DemoApps.Scenarios`, `GetScenariosAsync`, `BuildScenariosAsync` |
| config section `M2` (`M2:Store`, `M2__AdminToken`, ...) | `Scenario` |
| job, recurring, rate-limit and tag names `m2-step`, `m2-tick`, `m2-rate`, `m2`, ... and records folders `m2-<test>-<store>` | `scenario-…`; the per-store conformance records are `conformance-suite-<store>`, beside the existing `conformance-suite` |

`BELLHOP_ACCEPTANCE` and `BELLHOP_ACCEPTANCE_STORES` and every `Req` trait value are unchanged.

### Decisions and judgement calls

1. **TimeSourceRulesTests stays at the Packaging.Tests root.** It checks `src/BannedSymbols.txt`, a repository-wide build rule, not a package; none of the story's folders fits, and a one-file folder would not help.
2. **InlineHarness sits in `Inline/`**, beside the only tests that use it, as c9206fb6 keeps feature helpers (RetryTesting, ScheduleTesting) beside their tests. Script and the fixture jobs go to `TestSupport/` because the root harness tests use them too; Testing.Tests imports TestSupport with a `<Using>` item, as Bellhop.Tests does. CancelledRunTests covers both the harness and inline runs, so it stays at the root with the other harness tests.
3. **Packaging.Tests has per-file usings, no project-wide `<Using>`.** Its files are compiled into eight other projects, and a project-wide using would not follow them there. Acceptance.Tests already imported `Bellhop.Packaging.Tests` project-wide, so that one item became the four namespaces its linked files now live in (TestSupport, Packages, Dependencies, PublicApi); the other linkers change their one `using` line.
4. **Linked paths changed in** Acceptance, Dashboard, Docs, PostgreSql, Redis, SqlServer, Sqlite and StaticState tests. The `Link="Shared\X.cs"` names are unchanged.
5. **`Deprecation/` holds the record `Deprecation`**, so the type has its namespace's last name. Every use is inside that namespace, where the name binds to the type; code in a sibling namespace would have to write `Deprecation.Deprecation`. Left as the story names the folder.
6. **The app is renamed with its folder.** Nothing outside the acceptance project names `AcceptanceM2` (no solution entry, workflow, script or doc); the harness finds the copied folder and its dll by the folder and csproj names. The config section is `Scenario`, singular, so keys read `Scenario:Store` like the `Scenario…` types, while the folder and project are plural like the suite.
7. **Renames git does not pair.** ScenarioRoles, ScenarioStore and ScenarioCapturedLog are 4 to 11 lines, most of them the renamed type: the first two show as renames only below git's default 50% similarity (`-M40%`), ScenarioCapturedLog as a delete and an add. Every other move shows as a rename.
8. HostCompatibilityTests' cref to NodeKilledMidJobTests is qualified (`Resilience.NodeKilledMidJobTests`), and MixedVersionTests imports `Setup` for ConformanceSuiteFromPackagesTests. PublicTypeReaderTests expects the readers' types under their new namespaces.

### Verified

- `dotnet build Bellhop.slnx`: no warnings.
- Testing.Tests 93/93. Packaging.Tests 320/320 against packages packed once (`BELLHOP_PACKAGES_DIR`); without it, the class fixtures packed `src/` in parallel in one worktree and collided on the analyzers' obj files (25 fixture failures, file locks), the known entry in `stories/bugs-to-fix.md`. StaticState 46/46; Docs `ReleaseChecks` 68 passed, 1 skipped; Dashboard AuthContract and OpenApiCompatibility 107 passed, 3 skipped; Sqlite SchemaCompatibility 2 passed, 9 skipped (they need the packed baseline). Acceptance without `BELLHOP_ACCEPTANCE`: 99 tests discovered, all skipped.
- Acceptance with `BELLHOP_ACCEPTANCE=1` against the packed packages, after the rename: every `Scenarios` test on InMemory (7 passed: alerts, boundaries, composition, dashboard, job data, job kinds, keys and throttles; 6 skipped by design on a one-node in-process store), SimultaneousNodeStartTests on PostgreSQL, and both ConformanceSuiteFromPackagesTests (InMemory and PostgreSQL): all passed. They build and run the renamed app, so its project name, config keys, job and tag names and logger categories match the harness.
- After the review fixes (bc1fcc61), with `BELLHOP_ACCEPTANCE=1`: the per-store conformance theory on InMemory, now recorded in `conformance-suite-inmemory`, passed, and seven of the eight DashboardRunTests passed, the four widths from 360 px included, so the longer `scenario-` names fit the pages. The eighth, the keyboard test, failed on `#/dead-letters`, whose filter controls it saw twice; nothing of this story reaches that page's controls, and it is now an entry in `stories/bugs-to-fix.md`. Neither the gate nor CI runs the class.
- CI and scripts: `.github/workflows` and `eng/*.sh` filter by trait and project only, plus `Bellhop.Docs.Tests.ReleaseChecks`, which did not move.
- Code review (dotnet-code-reviewer, c64d8214..0919bd24): no must-fix. Fixed in bc1fcc61: comments the rename pushed past 120 columns, and the per-store conformance records no longer called a scenario. Recorded here rather than changed: the `Deprecation` record in the `Deprecation` namespace (decision 5), the `Scenario` config section (decision 6), the three small files git does not pair (decision 7), and `ScenarioStore` also serving the conformance theory as a plain store kind, as `M2Store` did.
- Gate: `bash eng/gate.sh` at bc1fcc61 (`artifacts/gate-final.log`), with other worktrees' gates running: 14,603 tests, 14,426 passed, 2 failed, 175 skipped. Every project this story touched passed, Packaging, Acceptance, Testing, Dashboard, Docs release checks, PostgreSql, Redis, SqlServer, Sqlite and StaticState included. The two failures are known flakes under load in classes this story does not touch, each recorded again in `stories/bugs-to-fix.md`: Docs `HealthEndpointsTests.WithTheStoreReachable_ReadinessPasses_…` and core `ChannelOutboundRulesTests.ASameOriginRedirectThatWouldTurnThePostIntoAGet_…(Webhook, 303)` (timed out at 10 s). Both classes passed alone straight after, 3 runs each.

### Where to look hardest

- The scenario app's renamed configuration keys and job names: only the opt-in acceptance run exercises them, and it ran on InMemory everywhere and on PostgreSQL for one scenario test and the conformance tests, not on SQL Server, SQLite or Redis.
- Merges with ST-106 and ST-107: both touch the same csproj item groups of Acceptance.Tests and the linking projects.
