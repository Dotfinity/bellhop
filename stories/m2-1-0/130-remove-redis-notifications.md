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
