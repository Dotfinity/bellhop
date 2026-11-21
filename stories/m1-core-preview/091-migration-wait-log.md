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

Status: not started

- Reproduce: `BELLHOP_ACCEPTANCE=1 dotnet test --project tests/Bellhop.Acceptance.Tests -- --filter-class "*.SimultaneousStartTests"`. The six nodes' logs are in `artifacts/acceptance/simultaneous-start/`.
- An alternative that keeps 1008 for every node: log the version read under the lock as the version reached, and say "nothing was left to apply" rather than "migrated". That still gives one 1008 per node of a deployment, so it fixes only the first problem.
