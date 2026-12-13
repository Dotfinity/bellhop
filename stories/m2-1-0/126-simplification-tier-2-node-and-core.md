# ST-126 — Simplification review, tier 2: node loops and core

**Milestone:** M2 · **Epic:** m2-1-0 · **Priority:** could · **Depends on:** ST-124 · **Kind:** refactor

## Context

Tier 2 of the simplification review (2026-12-08, not committed; tier 1 was ST-124). The node's duty classes copy the
same Start/Stop/Dispose/IsAlive lifecycle, and their catch blocks copy the same warn-then-still-failing branch. The
claim loop and the inline runner copy the side effects that follow an outcome write. `JobClient`, the managers and the
query types have smaller copies, and the Redis and PostgreSQL stores share a work signal. Every item uses the review's
adjusted proposal as re-checked against `a36fc441`. None changes public API, event ids, log categories or tested
messages.

## Acceptance criteria

- core-scheduling-nodes-1: an internal `DutyLoop` owns the stop signal, the loop task, and Start/Stop/Dispose/IsAlive for Heartbeat, LeaseRecovery, Promotion, RecurringTrigger, RetentionCleanup, NodeSampler, NotificationSender and NotificationDuty; `ClaimLoop` is unchanged. `WorkerLoopStopTests` also covers NodeSampler, NotificationSender and NotificationDuty.
- core-scheduling-nodes-8 + core-hosting-cross-1: `FailureStreak.Log(exception, warning, stillFailing)` replaces the warn/still-failing branch at the 17 sites that use a `FailureStreak`; each event keeps its logger, name and level.
- core-execution-1: an internal `OutcomeReporter` performs the post-write log, metrics, health, event and continuation steps for `ClaimLoop` and `InlineRunner`, on the caller's logger; the write strategy and decisions stay in the runners.
- core-execution-3: one logged store-call helper serves `QueueManager`, `ThrottleManager` and `JobClient`.
- core-execution-2: `JobClient` reports created jobs through one `ReportCreatedAsync`.
- core-storage-serialization-4: `JobQuery` and `DeadLetterQuery` validate their shared filters through one helper, in the same order.
- core-storage-serialization-8: `JobPayloads.WriteWithin` enforces the hard limit for its three callers; `JobPayloads.Write` stays limit-free.
- redis-1: one internal `WorkSignal` serves `RedisWakeups` and PostgreSQL's `WorkListener`; PostgreSQL still does not cancel waiters on dispose.
- redis-2: `RedisWakePublisher` coalesces each lane through a bounded channel; publish failures are still caught and logged once per outage.
- Build, tests and the gate pass.

## Notes

Status: not started.
