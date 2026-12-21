# ST-130 — Remove UseRedisNotifications

**Milestone:** M2 · **Epic:** m2-1-0 · **Priority:** should · **Depends on:** — · **Kind:** refactor

## Context

`UseRedisNotifications` only makes SQL Server and SQLite nodes start jobs sooner than the poll interval. It costs a
decorator that forwards every `IJobStore` member, a hook in core nothing else uses, and a test project. The owner chose
to remove it on 2026-12-21, before 1.0.0. The Redis store's own wake-ups stay.

## Acceptance criteria

- `RedisNotifyingJobStore`, `RedisWakePublisher`, `RedisNotificationOptions`, the `UseRedisNotifications` overloads and
  `DecorateStore` are gone, with their tests and the RedisNotifications test project.
- The Redis store's wake-ups work and are tested as before.
- No doc, skill, spec or comment names the feature; REQ-516 and REQ-517 are removed from the specs and the trace.

## Notes

Status: done (2026-12-21); the full gate runs once, after ST-135.

**Decisions**

- `RedisWakeups` is unchanged: none of its branches served only the removed mode. The namespace channel until the first
  claim and the borrowed multiplexer are both used by the Redis store.
- The shutdown test of the removed mode tested `RedisWakeups` taking its subscriptions off the application's multiplexer
  during an outage, which the Redis store does too. It is now `WakeupShutdownTests`, over a `RedisJobStore`.
- `CreateStore` and `UseStore` in `BellhopRegistration` are back to the shape they had before the hook.
- The dashboard tests give the node their wrapping store through `UseStore`. An in-memory node of theirs now counts as
  having a configured store, so it logs no `InMemoryStoreInUse`; no dashboard test looks for that event.
- The `configure` argument of the PostgreSQL and SQL Server conformance adapters existed only for the removed test
  project, so it went too.
- INV-501 and SCN-502 described only this feature and went with REQ-516 and REQ-517. ST-063 stays in the trace, owning
  nothing, as other stories depend on it.
- `specs/redis.modeled.json` and `specs/redis.findings.md` are stale until the next model run: their `specHash` names the
  `specs/redis.json` the 2026-11-08 run checked, from before the four items were removed. It was not recomputed, since a
  new hash would claim a model run that did not happen. No build, script or test reads it.
- The remark on `StoreCapabilities.PushNotifications`, which let a store not wake nodes for a job created in the
  application's transaction, went too. ST-063 added it for this feature only: PostgreSQL's NOTIFY is delivered at the
  application's commit, and the Redis store has no transactional enqueue.
- `CHANGELOG.md` still names the feature in the 1.0.0 entry ("with Redis or Valkey pub/sub wake-ups for the SQL
  stores"). That line and a "Removed" entry are written when the branch is merged.
- Event ids 4330 and 4331 are free again.

**Verified**

- `dotnet build Bellhop.slnx` with no warning, and filtered test classes: the Redis, docs, packaging and dashboard tests
  that cover the change, `StoreSelectionTests`, and the capability conformance of Redis, PostgreSQL and SQL Server.
- The full suites and the gate were not run here.

**Coverage lost**

- The conformance suites no longer run over a store wrapped by a forwarding decorator.
- Tests of a node starting, and polling, with Redis unreachable next to a SQL store.
- Tests of wrapping a store at all (`StoreDecorationTests`); choosing a store is still covered by `StoreSelectionTests`.
