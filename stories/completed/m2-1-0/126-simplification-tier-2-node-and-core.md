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

Status: done (2026-12-13), but for redis-2, skipped.

- core-scheduling-nodes-1: `DutyLoop` (`Start` returns whether it started the loop, `StopAsync(ct, alongside, beforeRelease)` whether this stop cleared it). The heartbeat records its clean stop and the alerts duty releases its lease when `StopAsync` returns true; the alerts duty passes `sender.StopAsync` as `alongside`, lease recovery its wait for the raised events as `beforeRelease`. `ClaimLoop` is unchanged. Two small shifts, both only when `Start` is called on a running loop, which nothing does: the heartbeat now builds its heartbeat record before the running check, and the heartbeat and alerts duty set their store field after the loop has started rather than before. The alerts duty's in-loop release now takes the loop's store as a parameter instead of reading that field. `WorkerLoopStopTests` covers the sampler and the alerts' duty and sender (the last two on a node with a notification rule).
- core-scheduling-nodes-8 + core-hosting-cross-1: `FailureStreak.Log(exception, warning, stillFailing)` at the 17 sites; every event keeps its logger, name, level and arguments (DashboardOverview's site through `DashboardLog`). `FailureStreakTests` is new: `FailureStreak` had no unit tests before.
- core-execution-1: `OutcomeReporter` with `ReportSucceededAsync`, `ReportFailedAsync` (retry or dead letter by the verdict's delay) and `ReportCancelledAsync`, each on the caller's logger. The claim loop's failure switch now maps Failed and DeadLettered to `ReportFailedAsync` and Cancelled to `ReportCancelledAsync`; a recorded state outside those three can only come from an earlier try whose answer was lost, whose continuations are `None`, so dropping the bare continuation report for it changes nothing. Both runners no longer take `ContinuationReporter`. `OutcomeReporterTests` (integration, as the reporter needs a host's services) pins the order: log line, health, event, then the continuations.
- core-execution-3: `StoreCalls.LoggedAsync` and `StoreCalls.IsCallersCancellation` in `Bellhop.Storage`; the managers still take the store outside the logged part. The identifier message builder is left out: its texts differ per call and tests pin them. RecurringJobManager is left out, as the review advised.
- core-execution-2: only `ReportCreatedAsync`; the optional `RequireNoNulls` was not added (two sites, different nouns).
- core-storage-serialization-8: `JobPayloads.WriteWithin` returns the payload and its size; three now-unused `using System.Text` lines went with it.
- core-storage-serialization-4: `JobFilterRules` (`RequireNames`, `RequireQueue`, `RequireTag`, `RequireRange`); the in-memory store's predicates are left alone (optional in the review).
- redis-1: `WorkSignal` (`WaitAsync`, `Set`, `CancelWaits`). Each store registers the wait under its own lock; only `RedisWakeups` calls `CancelWaits`, at disposal. PostgreSQL's listener still never cancels its waits, as the plan required. There is no PostgreSQL variant of `ShutdownOrderTests`; the PostgreSQL `NotificationTests` and `PostgresHostTests` and the Redis wake-up tests were run instead.
- redis-2, skipped: with a bounded channel a request counts as in flight only once the reader has taken it, which happens on the thread pool, so two requests made back to back on an idle lane merge into one PUBLISH where the lane published twice. `NotificationPublishTests.AWrite_PublishesOnItsChannel_OnlyWhenItsResultMadeWorkAvailable` pins the old count (a write's PUBLISH, then a sentinel's) and failed on 5 cases. Taking the item at once would need synchronous continuations, which would run the publish on the store caller's thread. The change was reverted.
- Gate: build, audit and pack passed. These tests failed, none in code this story touches, and each passed on a filtered rerun: PostgreSQL `ThrottleRaceTests` (known flaky), Redis Scn504 (known flaky), Redis `SentinelFailoverWorkTests` (Docker could not bind a host port), SQL Server `ClaimByIdConformanceTests` and `RequestRecordingTests` (the first rerun failed in the fixture at 0 ms, the second passed), and `ChannelHttpClientTests` (a 30 s timeout under load; the class also failed once while iterating with parallel agents, and passes alone).
