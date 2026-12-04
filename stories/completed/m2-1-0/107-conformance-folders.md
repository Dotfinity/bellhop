# ST-107 — Group the store conformance suite's base classes by area

**Milestone:** M2 · **Epic:** m2-1-0 · **Priority:** must · **Depends on:** ST-103 · **Kind:** refactor

## Context

See ST-106 for the owner's 2026-12-05 decision. `src/Bellhop.Storage.Conformance` has 33 public base classes at its root and a `Checks/` folder. A store author derives one test class per base class. Grouping the bases by area makes the suite easier to read, at the cost of a public namespace change before rc.1, which the owner accepted.

## Acceptance criteria

- The root keeps what a store author names first: ConformanceStore, StoreConformance and InMemoryConformanceStore. The other bases move into folders, each its own namespace:
  - `Jobs/`: BulkCreate, Claim, ClaimById, Promotion, Result, Parameter, UniqueKey, JobIndex, JobLog, QueryJobs, PagedRead, Capability, Namespace, Schema
  - `Batches/`: Batch, BatchProperty, Continuation
  - `Recurring/`: RecurringDefinition, RecurringHistory, RecurringTrigger
  - `Notifications/`: Notification, NotificationCooldown, NotificationEvaluation, NotificationEvaluationRace
  - `Operations/`: ApiKey, Launch, NodeSample, Tag, TagSummary, ThrottleKey
- `Checks/` keeps its contents. Its public types BatchStoreChecks and ContinuationStoreChecks move to their area only if that reads better; record the choice in the Notes.
- Every consumer compiles with the new namespaces: the Redis, PostgreSql, SqlServer, Sqlite and RedisNotifications tests, the Acceptance tests, the docs snippets and the samples. Where a project uses many of them, it adds `<Using>` items in its csproj rather than per-file usings.
- Only the C# changes. The docs (`docs/store-conformance.md`) are ST-112's, but list in the Notes every public type's old and new full name and every doc page that names one.
- The conformance tests of every store pass; the gate passes.
- Moving public types fails the API compatibility check against `BellhopReleaseBaseline`, and possibly the upgrade test that builds on the baseline packages. Don't suppress that and don't move the baseline: the merge to main moves it in its own `build:` commit right after this story. Record the failing tests in the Notes. Every other test must pass.

## Notes

Status: done (2026-12-05)

### Layout

- The root keeps ConformanceStore, StoreConformance and InMemoryConformanceStore, as the story says. `Checks/` is unchanged.
- The 30 bases moved with `git mv` and had their namespace line changed in the same commit, because IDE0130 rejects a moved file whose namespace no longer matches its folder. Git sees each move as a rename at 97-99% similarity.
- **BatchStoreChecks and ContinuationStoreChecks stay in `Checks/`.** They are `internal static`, not public. Like the other 44 files of `Checks/`, they are shared by the bases and by the store tests through InternalsVisibleTo. The store tests import them with one `<Using Include="Bellhop.Storage.Conformance.Checks" />`. Moving two of them to `Batches/` would split that folder and cost the store tests another using, and it would not make the bases read any better.

### What the move needed beyond the namespace lines

- Six bases in other areas name `NamespaceConformance.Pairs` in their `[MemberData]`, so each now has `using Bellhop.Storage.Conformance.Jobs;`. Those are ApiKey, Launch, NodeSample, TagSummary and ThrottleKey in `Operations/`, and RecurringHistory in `Recurring/`.
- **The new `Recurring` namespace hides the `EvaluationStore.Recurring(...)` helper.** Inside `Bellhop.Storage.Conformance.Checks`, the name `Recurring` now resolves to the namespace `Bellhop.Storage.Conformance.Recurring` before the file's `using static EvaluationStore` is consulted (CS0118). The 11 calls in NotificationConditionStoreChecks and NotificationEvaluationStoreChecks now say `EvaluationStore.Recurring(...)`. The other `Recurring(...)` helpers (LaunchStoreChecks, NamespaceStoreChecks) are members of the calling class, so the namespace does not hide them.
- **A cref in NotificationCooldownConformance.** It named `Notifications.NotificationDigest.MaxSubjects`, which now binds to the suite's own `Notifications` namespace. It now names `Bellhop.Notifications.NotificationDigest.MaxSubjects`.
- **The acceptance test `ConformanceSuiteFromPackagesTests` matched a derived class's base by namespace as text.** `AppClasses` compared the base's namespace with `Bellhop.Storage.Conformance` exactly, so it would have found no suite classes after the move. It now also accepts that namespace's children. The solution build does not catch this, because the acceptance run is off in the gate; the code reviewer found it.

### Consumers

- Five `<Using>` items, one for each area namespace, were added to the projects that derive many suites:
  - Bellhop.Tests, Bellhop.PostgreSql.Tests, Bellhop.Redis.Tests, Bellhop.SqlServer.Tests, Bellhop.Sqlite.Tests and Bellhop.RedisNotifications.Tests;
  - the acceptance apps `Apps/Conformance` (AcceptanceConformance), `Apps/ConformanceRedis`, `Apps/ConformanceSqlServer` and `Apps/ConformanceSqlite`. The last three compile the store tests' conformance files against the packed packages, so their usings must match the store tests' projects.
- No per-file using changed in a test project. The only other test edits are the two crefs in `Bellhop.Tests/Conformance/OtherNamespaces*Store.cs`, now `Storage.Conformance.Jobs.NamespaceConformance`, and the `AppClasses` change above.
- The two docs snippets (`MyStoreClaimTests`, `MyStoreBatchTests`) have per-file usings (`.Jobs`, `.Batches`), as a store author would write them. Their `#region`s do not include the usings, so the page's code is unchanged.
- Samples, Dashboard.Tests, Docs.Tests, EntityFrameworkCore.Tests and StaticState.Tests name only root or `Checks` types and did not change.
- AcceptanceConformance stands for a store author's project. With csproj usings, its `Suites.cs` files do not show the usings an author writes. ST-112's page should say that a suite class needs its area's namespace.

### Old and new full names (for ST-112's changelog)

| Old | New |
|---|---|
| `Bellhop.Storage.Conformance.BulkCreateConformance` | `Bellhop.Storage.Conformance.Jobs.BulkCreateConformance` |
| `Bellhop.Storage.Conformance.ClaimConformance` | `Bellhop.Storage.Conformance.Jobs.ClaimConformance` |
| `Bellhop.Storage.Conformance.ClaimByIdConformance` | `Bellhop.Storage.Conformance.Jobs.ClaimByIdConformance` |
| `Bellhop.Storage.Conformance.PromotionConformance` | `Bellhop.Storage.Conformance.Jobs.PromotionConformance` |
| `Bellhop.Storage.Conformance.ResultConformance` | `Bellhop.Storage.Conformance.Jobs.ResultConformance` |
| `Bellhop.Storage.Conformance.ParameterConformance` | `Bellhop.Storage.Conformance.Jobs.ParameterConformance` |
| `Bellhop.Storage.Conformance.UniqueKeyConformance` | `Bellhop.Storage.Conformance.Jobs.UniqueKeyConformance` |
| `Bellhop.Storage.Conformance.JobIndexConformance` | `Bellhop.Storage.Conformance.Jobs.JobIndexConformance` |
| `Bellhop.Storage.Conformance.JobLogConformance` | `Bellhop.Storage.Conformance.Jobs.JobLogConformance` |
| `Bellhop.Storage.Conformance.QueryJobsConformance` | `Bellhop.Storage.Conformance.Jobs.QueryJobsConformance` |
| `Bellhop.Storage.Conformance.PagedReadConformance` | `Bellhop.Storage.Conformance.Jobs.PagedReadConformance` |
| `Bellhop.Storage.Conformance.CapabilityConformance` | `Bellhop.Storage.Conformance.Jobs.CapabilityConformance` |
| `Bellhop.Storage.Conformance.NamespaceConformance` | `Bellhop.Storage.Conformance.Jobs.NamespaceConformance` |
| `Bellhop.Storage.Conformance.SchemaConformance` | `Bellhop.Storage.Conformance.Jobs.SchemaConformance` |
| `Bellhop.Storage.Conformance.BatchConformance` | `Bellhop.Storage.Conformance.Batches.BatchConformance` |
| `Bellhop.Storage.Conformance.BatchPropertyConformance` | `Bellhop.Storage.Conformance.Batches.BatchPropertyConformance` |
| `Bellhop.Storage.Conformance.ContinuationConformance` | `Bellhop.Storage.Conformance.Batches.ContinuationConformance` |
| `Bellhop.Storage.Conformance.RecurringDefinitionConformance` | `Bellhop.Storage.Conformance.Recurring.RecurringDefinitionConformance` |
| `Bellhop.Storage.Conformance.RecurringHistoryConformance` | `Bellhop.Storage.Conformance.Recurring.RecurringHistoryConformance` |
| `Bellhop.Storage.Conformance.RecurringTriggerConformance` | `Bellhop.Storage.Conformance.Recurring.RecurringTriggerConformance` |
| `Bellhop.Storage.Conformance.NotificationConformance` | `Bellhop.Storage.Conformance.Notifications.NotificationConformance` |
| `Bellhop.Storage.Conformance.NotificationCooldownConformance` | `Bellhop.Storage.Conformance.Notifications.NotificationCooldownConformance` |
| `Bellhop.Storage.Conformance.NotificationEvaluationConformance` | `Bellhop.Storage.Conformance.Notifications.NotificationEvaluationConformance` |
| `Bellhop.Storage.Conformance.NotificationEvaluationRaceConformance` | `Bellhop.Storage.Conformance.Notifications.NotificationEvaluationRaceConformance` |
| `Bellhop.Storage.Conformance.ApiKeyConformance` | `Bellhop.Storage.Conformance.Operations.ApiKeyConformance` |
| `Bellhop.Storage.Conformance.LaunchConformance` | `Bellhop.Storage.Conformance.Operations.LaunchConformance` |
| `Bellhop.Storage.Conformance.NodeSampleConformance` | `Bellhop.Storage.Conformance.Operations.NodeSampleConformance` |
| `Bellhop.Storage.Conformance.TagConformance` | `Bellhop.Storage.Conformance.Operations.TagConformance` |
| `Bellhop.Storage.Conformance.TagSummaryConformance` | `Bellhop.Storage.Conformance.Operations.TagSummaryConformance` |
| `Bellhop.Storage.Conformance.ThrottleKeyConformance` | `Bellhop.Storage.Conformance.Operations.ThrottleKeyConformance` |

### Doc pages that name a moved type (left to ST-112)

- `docs/store-conformance.md` names all 30 by simple name and shows no using line. A store author now needs the area namespace of each suite they derive.
- `docs/concepts.md` names `BatchPropertyConformance` and `ContinuationConformance`.
- `CHANGELOG.md` names `PromotionConformance`.
- `README.md`, `docs/README.md` and `specs/technical-specifications.md` name only the package, and need no change.

### Tests and gate

- While iterating: `dotnet build Bellhop.slnx` passed with no warnings. Bellhop.Tests passed 5,495 of 5,498 with 3 skipped; that includes ConformanceCoverageTests, ConformanceMutationTests and the in-memory store's conformance classes. Bellhop.Sqlite.Tests passed 749 of 760 with 11 skipped.
- **Gate** (`bash eng/gate.sh`, log in the worktree's `artifacts/st107-gate.log`): 14,603 tests, 14,427 passed, 175 skipped, 1 failed. Every store's conformance tests passed in it: PostgreSql, Redis, SqlServer, Sqlite, RedisNotifications and the in-memory store in Bellhop.Tests.
  - The one failure was `ChannelOutboundRulesTests.ARedirectPastMaxRedirects_IsNotFollowed_AndIsARejection(type: Teams)`. It timed out after 30 s waiting for the sender to claim an attempt, while other worktrees were running gates. It does not touch the conformance suite. The class passed rerun alone, 60 of 60.
- **No baseline failure.** `BellhopReleaseBaseline` is 0.1.0 and this build is 1.0.0, a new major. So `ApiCompatibilityTests` skips ("breaking changes are allowed"), and the pack's compatibility check did not fail either. The gate runs the acceptance tests skipped: they need `BELLHOP_ACCEPTANCE=1`.
- **The conformance-from-packages acceptance test, run outside the gate** with `BELLHOP_ACCEPTANCE=1` on the gate's packages, `--filter-class "Bellhop.Acceptance.Tests.ConformanceSuiteFromPackagesTests"`: 6 of 6 passed in 19 minutes (log in the worktree's `artifacts/st107-acceptance.log`). That covers the store author's app on the in-memory store and PostgreSQL, and each of the five stores' suites. It proves that the acceptance apps compile with their new `<Using>` items, and that `AppClasses` finds every suite class in its area namespace. The upgrade tests were not run: no upgrade app names a moved type.
