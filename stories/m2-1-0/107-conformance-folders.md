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

Status: not started
