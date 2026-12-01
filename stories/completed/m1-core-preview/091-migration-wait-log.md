# ST-091 — Log a node that found the schema migrated as found, not as a migration from version 0 to 0

**Milestone:** M1 · **Epic:** m1-core-preview · **Priority:** could · **Depends on:** ST-016, ST-029 · **Kind:** bug

## Context

Found by ST-037's acceptance run on 2026-11-21. Six worker nodes, three worker services and three console apps, started at the same moment against an empty PostgreSQL database. One applied migrations 1 to 3 and logged event 1008 (SchemaMigrated) "Bellhop migrated the store's schema from version 0 to version 3: applied 1 (…), 2 (…), 3 (…)". The other five logged 4000 (MigrationLockWaiting), waited for the lock and read the version again, as hosting REQ-42 asks. Then each of them also logged 1008 at Information:

> Bellhop migrated the store's schema from version 0 to version 0: nothing was applied.

That line is wrong in two ways:

- **"from version 0 to version 0".** Under the lock the node read version 3, the version it then runs on, and its NodeRunning summary says "schema version 3 (expected 3)". The 0 is the version it read before it waited. `BellhopHostedService.MigrateAsync` logs `before.StoredVersion`, and when nothing was applied it takes that for the version reached too (`applied.Count == 0 ? before.StoredVersion : …`).
- **"migrated".** The node applied nothing. An operator who filters on event 1008 to find out which node migrated the schema, and when, gets one line per node of the deployment, not one per migration.

Hosting REQ-22 says a node that applies the migrations shall "log what it did". This node did nothing but wait and read the version again, so it should not log a migration. The behaviour itself is right; only the log is wrong.

The waiting node's "nothing was applied" text is deliberate and tested: `tests/Bellhop.Tests/Hosting/MigrationLockTests.cs` and `tests/Bellhop.PostgreSql.Tests/MigrationLockTests.cs` assert it. The comment above the call says it reports what this node applied, not the store's version. So this story changes a tested behaviour, and needs the owner's choice between the options below.

## Acceptance criteria

- A node that applied at least one migration logs 1008 as today: the version it found before and the version its last migration reached, with what it applied.
- A node that applied nothing, because another node migrated while it waited for the lock, does not log 1008 at all. It logs the version it found instead: a new event in the node range, or 4000's follow-up in the PostgreSQL range, "the schema is at version N, which another node migrated; nothing to apply". Which event it is, is the owner's choice and goes into docs/event-ids.md.
- In the six-node start, exactly one node logs 1008. `SimultaneousStartTests` in `tests/Bellhop.Acceptance.Tests` then asserts that directly, not through the Migrations value.
- The two MigrationLockTests check the new wording, and a test on the in-memory store proves that a node which applied nothing logs no 1008.

## Notes

Status: done (2026-12-01)

- Reproduce: `BELLHOP_ACCEPTANCE=1 dotnet test --project tests/Bellhop.Acceptance.Tests -- --filter-class "*.SimultaneousStartTests"`. The six nodes' logs are in `artifacts/acceptance/simultaneous-start/`.
- An alternative that keeps 1008 for every node: log the version read under the lock as the version reached, and say "nothing was left to apply" rather than "migrated". That still gives one 1008 per node of a deployment, so it fixes only the first problem. Not taken.

### Root cause

`BellhopHostedService.MigrateAsync` logged SchemaMigrated (1008) for every call of `IJobStore.MigrateAsync`, whatever it returned. When the store applied nothing, the code took the version the node had read before the call, `before.StoredVersion`, as the version reached too, and `DescribeMigrations` said "nothing was applied". A node that read version 0, waited for the PostgreSQL migration lock and found the schema migrated so logged "from version 0 to version 0: nothing was applied", although it then ran on the version it read again after the call. ST-006 (7c7e7ae) had moved the log before that re-read on purpose, so a migration that was applied is recorded even when the re-read fails; that reason holds only for a node that applied something.

### Fix

- **1008 SchemaMigrated** is logged only when the store applied at least one migration, as before: before the re-read, from the version read before to the highest version applied, with what was applied. Its id, name and message are unchanged. The value "nothing was applied" of `{Migrations}` no longer occurs.
- **New 1029 SchemaFoundMigrated** (Information) for a node whose `MigrateAsync` applied nothing: "Bellhop found the store's schema already migrated to version {SchemaVersion}, by another node or a migration script, since this node read version {ReadVersion}; this node applied nothing." It is logged after the re-read and only once the version found passes the checks (not newer, not short), so it names the version the node runs on. A node that cannot read the schema again, or finds a newer or short one, logs neither event; the start retries the store or fails with its own message, as before.
- The failure for a store that applied nothing and still reports a short version now starts "Bellhop's migration applied nothing, but the store reports version N afterwards", not "Bellhop migrated the store's schema". Only a store that breaks the `MigrateAsync` contract reaches it.
- `docs/event-ids.md` has the 1029 row; `EventIdCatalogueTests` and `LogCatalogueTests` hold the code and the catalogue together.

### Decisions and trade-offs

- **A core node event, not a PostgreSQL follow-up to 4000.** The story left the event to the owner. The coordinator was told the proposal (id, name, wording, and why) before the fix and did not ask for another. The decision "applied nothing" is made in the hosted service for every store, and a node can find the work done without ever waiting: another node may finish between its first read and its lock attempt, and then no 4000 is logged. A follow-up in the PostgreSQL range would miss that node and any other store.
- **1029, the first free id of the startup block** (1000 to 1034). It was never used before (`git log -S`); 1030 and 1031 stay free.
- **"by another node or a migration script".** Review found that the first wording, "by another node", stated something the node does not know: an operator who runs the script by hand during a deploy, as the AutoMigrate-off failure tells them to, gets the same log, and would look for another node's 1008 in vain.
- **The read version stays in the message.** It is what the node based its decision to migrate on, and named as such it cannot be mistaken for the version reached.
- **No migration.** The change is in logging only.

### How it is proved (Req REQ-22, REQ-42, REQ-18, REQ-25, NFR-4, TECH-126)

- `tests/Bellhop.Tests/Hosting/SchemaStartupTests.cs`
  - `MigrationThatAppliesNothing_LogsTheVersionTheNodeFound_NotAMigration` replaces the test that pinned the old line. It is the regression test: a store that reads 0 and is found at 3 logs no 1008, logs 1029 with id, level and exact message, after the re-read and before NodeRunning.
  - `MigrationThatAppliesNothing_AndFindsAnotherVersionThanExpected_FailsTheStart_WithoutLoggingItFound` (short and newer versions) and `MigrationThatAppliesNothing_ThenReadingTheSchemaFails_LogsNeitherAMigrationNorAFind_AndTheStoreIsRetried` cover the failure paths.
- `tests/Bellhop.Tests/Hosting/MigrationLockTests.cs`, over the in-memory store with a shared schema and a real lock: three nodes start together; only the lock holder logs 1008, from 1 to 3; the two waiters log 1029 with SchemaVersion 3 and ReadVersion 1. The random property over starts, failures and cancellations now checks, for every running node, that it logs 1008 when it applied migrations, 1029 when it called `MigrateAsync` and applied nothing, and neither when it read the schema already migrated.
- `tests/Bellhop.PostgreSql.Tests/MigrationLockTests.cs`: four nodes on PostgreSQL, the lock held by a blocked migration: one 1008 from 0 to 13, three 1029 with the exact message.
- `tests/Bellhop.Acceptance.Tests/SimultaneousStartTests.cs`: in the six-process start, exactly one node logs 1008; the other five each log one 1029, with the version the migrating node reached and a read version below it. The read version is not required to be 0: each PostgreSQL migration commits on its own, so a process can read a version in between.
- **Fails without the fix**, checked twice. Before the product change, the core tests failed 5 of 79 with the bug as observed, "Bellhop migrated the store's schema from version 0 to version 0: nothing was applied." (and "from version 1 to version 1" for the three-node start). With the fixed tests and `BellhopHostedService.cs` reverted to main, the PostgreSQL `MigrationLockTests` failed 1 of 8: four nodes logged 1008 where one was expected.

### Verified

- Filtered runs after the review fixes: `Bellhop.Tests` Hosting and Logging namespaces, `EventIdCatalogueTests`, PostgreSQL `MigrationLockTests` and `SchemaMigrationTests`, and the acceptance `SimultaneousStartTests`, `MinimalSetupTests` and `GettingStartedFromNewWebTests` (`BELLHOP_ACCEPTANCE=1`) all pass. The acceptance run's logs show worker-1 migrating from 0 to 13 and the other five logging 1029 at version 13.
- Gates (`bash eng/gate.sh`, `artifacts/gate-st091*.log`): the first three each failed on test races outside the story, recorded below. The fourth, on f0d481b, passed: 7118 tests, 0 failed, 26 skipped.
- Code review (dotnet-code-reviewer) found no correctness issue in the fix. Its findings are applied in 3fc3d66: the 1029 wording no longer claims another node, the short-schema failure is worded by case, and the remaining paths are tested.
- Security review (/security-review, scoped to the branch): no findings. The change adds one log event with two integers and rewords one exception message; no input, secret or boundary is involved.

### Fixes outside the story, found by its gates

Each failure was investigated before it was fixed. None is a product bug, and each fix is its own commit. None of them touches ST-091's change.

| Gate | Failure | Cause | Proof | Fix |
|---|---|---|---|---|
| 1 | `ChannelOutboundRulesTests.AHostOffTheAllowlist_IsRefused_AndTheDeliveryIsFailedAtOnce(Slack)`: failed-delivery counter 0, expected 1 | The sender logs NotificationDeliveryFailed, then adds to `bellhop.notifications.failed`. `ChannelHarness.AttemptAsync` waits only for the log. | A spin between the log and the counter failed all 15 refusal cases. | The refusal check waits for the counted failure, then asserts exactly 1 (d9e56d5). |
| 2 | `NamespaceHostTests.TwoApplicationsOfTwoNodesEach_…`: 24 of a's 25 jobs Succeeded | The test waited for the handlers to have run. A node writes a job's success after its handler returns. | A spin in the handler after it recorded job a/25 gave 24 of 25. A dump of the store at the count showed one job not Succeeded: job a/25, Processing, its lease and both transitions held by a node of namespace a. No transition in the store was written by a node of another namespace, so INV-125 held. | The test polls until every success is recorded; the per-namespace counts stay exact. With the spin it passes, so the job is not left Processing (1c2463d). |
| 3 | `DashboardOverviewTests.TheOnlyWorkersLastHeartbeat_…(299, running)`: not running | The heartbeat was moved 299 s back on the server's clock before a web application started. The overview reads now() later, so a start over a second long crossed the 5-minute NodeLostAfter. | A spin before the overview failed it every time. | FrozenNow, as in ST-094: the heartbeat is recorded at a frozen now(), which moves exactly 299 or 301 s on, and the application connects with that now(). FrozenNow exposes its connection string for this (e6034da). |
| 3 | `NamespaceStoreTests.TheNotificationLease_RulesAndDeliveries_AreShared_…(default, billing)`: due list empty | Deliveries are store-wide. Neither the full read nor the due read filters by namespace, and the full read just before the due read saw the delivery. The due read adds only `next_attempt_at <= now()`, which was set to now() in an earlier statement, and the Docker VM's clock can step back between statements (ST-034, ST-094). | Reading with b's sessions on a now() 1 s behind a's gave the same failure, with the same message at NamespaceStoreChecks.cs:508. | The PostgreSQL run of this check uses a frozen now() for both namespaces (ab7ed24). |

### Where to look hardest

- `BellhopHostedService.MigrateAsync`: 1008 stays before the re-read, 1029 comes after the version checks. Operators who counted 1008 lines per deployment, or matched "nothing was applied", now get one 1008 per migration and 1029 for the rest.
