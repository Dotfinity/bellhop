# Health checks

Bellhop adds a health check that reports the node Healthy, Degraded or Unhealthy:

<!-- snippet: docs/snippets/Bellhop.Docs.Snippets/Operations/HealthEndpoints.cs#health-registration -->
```csharp
builder.Services.AddHealthChecks().AddBellhopHealthCheck(tags: ["ready"]);
```

## Map it to readiness, not liveness

A database outage must not take your application down. While the store cannot be reached the node keeps retrying, the host keeps running, and the check reports Unhealthy.

An orchestrator that restarts on a failed liveness probe would restart the pod in a loop for as long as the outage lasts. One that takes the pod out of readiness waits:

<!-- snippet: docs/snippets/Bellhop.Docs.Snippets/Operations/HealthEndpoints.cs#health-endpoints -->
```csharp
app.MapHealthChecks("/health/ready", new HealthCheckOptions { Predicate = check => check.Tags.Contains("ready") });
// Liveness runs no check, so a store outage never restarts the pod.
app.MapHealthChecks("/health/live", new HealthCheckOptions { Predicate = _ => false });
```

ASP.NET Core's health endpoints answer Degraded with 200, so readiness fails only while the node is Unhealthy.

## What the check reports

| Status | While |
|---|---|
| Unhealthy | the node is still starting |
| Unhealthy | the store does not answer, or its schema is not one this version runs on |
| Unhealthy | on a worker node, its loops have stopped or keep failing |
| Degraded | jobs wait longer than `SchedulingLagThreshold` (60 seconds) to be claimed |
| Degraded | failures and dead letters on this node pass their thresholds |

After an Unhealthy run, the first passing run reports Degraded, and the node reports Healthy again only after `HealthyAfterPasses` (3) passing runs in a row.

[`MinNodesAlive`](#minnodesalive) can also make worker nodes Unhealthy, and the Redis store also reports Degraded [when its memory fills](#the-redis-store-memory-and-persistence) and [after a reset](#the-redis-store-after-a-reset).

## `MinNodesAlive`

> **`MinNodesAlive` fails every worker node at the same moment.** Use it for alerting or readiness, never for liveness.

With `Bellhop:MinNodesAlive` above its default of 1, each worker node reports Unhealthy while fewer worker nodes than that have sent a heartbeat within `NodeLostAfter` (5 minutes). They all see the same count, so they all fail together: an orchestrator that restarts on Unhealthy restarts the whole cluster at once.

Nodes that only enqueue (`AddClient`) never evaluate it, so a lost worker never takes a web API out of readiness.

## Securing the probes

- The check's description names only exception types, but the result carries the exception. Keep the default response writer on probes that anyone can reach, since a writer that serializes the entries would publish exception messages.
- Each readiness probe reads the store, so restrict the probes to your orchestrator where you can (for example with `RequireHost` on a management port).

## The Redis store: memory and persistence

On the Redis store, every result also carries:

- the server's persistence mode (`redis.persistence`: `aof`, `snapshot-or-none` or `unknown`);
- when INFO gives them, its `redis.used_memory` and `redis.maxmemory` in bytes.

The check reports Degraded while used_memory is above `MemoryDegradedShare` (0.8, set in `UseRedis`) of maxmemory, so you hear of it before the server refuses writes. A server with no maxmemory (0) never does.

## The Redis store after a reset

The Redis store detects that its data was reset, as after `FLUSHALL`, a restore from an older copy or a failover to a lagging replica. Worker nodes then pause claims for one `LeaseDuration` while the store reconciles. Settings made at runtime may have been lost, so the check reports Degraded until an operator acknowledges the reset on the dashboard.

### How a reset is detected

Each namespace keeps a generation marker that worker nodes move forward every `RecurringReconcileInterval` (5 minutes, set in `UseRedis`). A worker that finds it missing, or older than the value it last saw, logs `StoreWasReset` (4315, Error) and replaces it.

A rollback to data less than `RecurringReconcileInterval` old is not detected.

### Reconciliation

The Redis store reports Degraded while it reconciles. Every worker node pauses claims and recurring occurrences while it writes its registration and code-defined recurring jobs again. The pause lasts one `LeaseDuration` (60 seconds) after that started, so running jobs re-assert their leases first.

The other workers join silently (`StoreReconciliationJoined`, 4317), and each logs `StoreReconciled` (4318) when its pause ends.

During the pause:

- Enqueues are never held.
- Due recurring instants are handled by their misfire policy when the pause ends.
- A trigger-now fails with a message that says to try again.

### A new server

The first worker on a new server does the same without a report (`StoreInitialised`, 4316), so the first claim on a new installation waits one `LeaseDuration`. A first marker on a new server records nothing.

Nodes without the worker, and a `BellhopTestHarness` worker, which the test drives, never write the marker: on a server that only they use, nothing is claimed until a worker node starts. Inline execution is refused the same way: its call throws and the job stays enqueued.

### What a reset may have lost

The worker that detected a reset also logs `StoreResetStateLost` (4320, Error). These may have been lost and are back at their defaults:

- runtime-defined recurring jobs;
- the maintenance pause;
- queue pauses;
- runtime throttle limits;
- recurring-job pauses, so a paused code-defined recurring job is Active again.

Nodes keep no copy of them, so set again what you still need.

### Acknowledging a reset

Every node that uses the store, worker or not, reports Degraded until an operator acknowledges the reset on the dashboard, long after the reconciliation has ended. The result carries the reset's time in `redis.unacknowledged_reset`.

While a reset is unacknowledged, the dashboard's Overview page shows it in a warning banner with its time and what may have been lost:

1. Check those settings and set again what you still need.
2. Press Acknowledge on the banner and confirm.

The button needs operate permission, and a viewer sees the banner without it. The dashboard's audit log names the action `acknowledge store reset` and the reset's time.

The JSON API does the same in two calls:

- `GET {path}/api/store/reset` reads the record. It answers `{"reset": null}` for none, or the reset's `resetAt`, `acknowledged` and `acknowledgedAt`.
- `POST {path}/api/store/reset/acknowledge` with the body `{"resetAt": "..."}` acknowledges it. The body carries the `resetAt` as read, so a reset recorded after you looked is not acknowledged unseen.

The acknowledgement answers:

| Status | When |
|---|---|
| 200, with the reset | it is acknowledged, by this call or an earlier one |
| 409, and nothing changes | a reset was recorded after the one you read |
| 404 | no reset is recorded |

A store that records no resets, any but the Redis store, answers `{"reset": null}` and refuses the acknowledgement with 409.

<details markdown="1">
<summary>How the store keeps the reset's record</summary>

The script that replaced the marker records the reset in the store as unacknowledged in the same step, so the record stays even when its reply is lost.

While the detecting worker runs, it checks the record after each heartbeat:

- if a later loss that no node detected removed it, it writes it again (`StoreResetRecordRestored`, 4321, Warning);
- once it finds the reset acknowledged it stops (`StoreResetAcknowledged`, 4322).

The store keeps one record: a later reset replaces it, and an acknowledgement covers every reset recorded before it.

</details>

### Jobs that were running

Jobs that were running when the store was reset keep running. What becomes of a run's record depends on when the run next writes to the store:

<details markdown="1">
<summary>A run that writes during the reconciliation gets its record back</summary>

While the store reconciles, a run whose record the reset erased writes it again at its next lease renewal or progress write (`RunRecordRecreated`, 4323, Warning).

- The record is written as Processing with its lease, queue, concurrency key, unique key and recurring occurrence, so no second job takes its concurrency slot, queue limit, unique key or overlap once claims resume.
- Its history before the reset, its batch, its parent and its progress are gone.

A job that took the run's unique key during the pause never ran, and is cancelled in the same write with reason `DuplicateAfterReset` (`DuplicateCancelledAfterReset`, 4324, Warning): enqueue it again if it is still wanted. The node raises no job event, hook or notification for that cancel; its only trace is the job's state and history, and warning 4324.

</details>

<details markdown="1">
<summary>A run that writes too late, or whose unique key is taken, gets nothing back</summary>

A run that renews its lease after the reconciliation has ended, or once its lease has passed, gets nothing back, as any run whose lease expired.

So does a run whose unique key a Processing or Failed job holds by then, as after the run's record was deleted by hand or evicted before the reset and a second job with the key was claimed. The first run to write its record again keeps the key, so two active jobs never hold one.

</details>

<details markdown="1">
<summary>A run that finishes without its record keeps only its outcome</summary>

A run that finishes after the reset without its record keeps its outcome in a minimal record, written only when the store was reset since its claim. The record is Succeeded, DeadLettered for any failure, or Cancelled, with one transition that names the node and the reason `RecreatedAfterReset` (`RunOutcomeRecreated`, 4325, Warning, which names the state kept).

- A failure kept so is never retried, even though the node logs that it scheduled a retry.
- A success's result and the job's continuations and batch are not kept.

</details>
