# After a Redis reset

The Redis store detects that its data was reset, as after `FLUSHALL`, a restore from an older copy or a failover to a lagging replica. This page is for whoever operates a Redis store. It follows a reset in order: how the store detects it, the pause that follows, what you check, how you acknowledge it, and what became of the jobs that were running.

The resets the store cannot detect are listed under [What can be lost](redis.md#what-can-be-lost).

## How a reset is detected

Each namespace keeps a generation marker that worker nodes move forward every `RecurringReconcileInterval` (5 minutes, set in `UseRedis`). A worker that finds it missing, or older than the value it last saw, logs `StoreWasReset` (4315, Error) and replaces it.

A rollback to data less than `RecurringReconcileInterval` old is not detected.

## The pause while the store reconciles

After a reset the store reconciles. Every worker node pauses claims and recurring occurrences while it writes its registration and code-defined recurring jobs again. The pause lasts one `LeaseDuration` (60 seconds) after that started, so running jobs re-assert their leases first. The health check reports Degraded while the store reconciles.

The other workers join silently (`StoreReconciliationJoined`, 4317), and each logs `StoreReconciled` (4318) when its pause ends.

During the pause:

- Enqueues are never held: the jobs wait, enqueued, until the pause ends.
- Due recurring instants are handled by their misfire policy when the pause ends.
- A trigger-now fails with a message that says to try again.

## What a reset may have lost

The worker that detected a reset also logs `StoreResetStateLost` (4320, Error). Settings made at runtime may have been lost and are back at their defaults:

- runtime-defined recurring jobs;
- the maintenance pause;
- queue pauses;
- runtime throttle limits;
- recurring-job pauses, so a paused code-defined recurring job is Active again.

Nodes keep no copy of them, so set again what you still need.

## Acknowledging a reset

Because those settings may have been lost, the health check reports Degraded until an operator acknowledges the reset on the dashboard. It does so on every node that uses the store, worker or not, long after the reconciliation has ended. The check's result carries the reset's time in `redis.unacknowledged_reset`.

### On the dashboard

While a reset is unacknowledged, the dashboard's Overview page shows it in a warning banner with its time and what may have been lost. The **Acknowledge** button needs operate permission, and a viewer sees the banner without it.

1. Check the settings the banner lists.
2. Set again the ones you still need.
3. Press **Acknowledge** on the banner.
4. Confirm.

The dashboard's audit log names the action `acknowledge store reset` and the reset's time.

### Through the JSON API

The JSON API does the same in two calls, where `{path}` is the path the dashboard is mapped at:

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

## Jobs that were running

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

## A new server

The first worker on a new server reconciles the same way, with the same pause but without a report (`StoreInitialised`, 4316). So the first claim on a new installation waits one `LeaseDuration`. A first marker on a new server records no reset.

Nodes without the worker, and a `BellhopTestHarness` worker, which the test drives, never write the marker: on a server that only they use, nothing is claimed until a worker node starts. Inline execution is refused the same way: its call throws and the job stays enqueued.

## Next steps

- [The Redis store](redis.md): what the store can lose, and the servers that lose less.
- [Health checks](../health-checks.md): everything the readiness check reports.
- [Redis script rules](../redis-scripts.md#the-generation-marker): the generation marker and the reset record, key by key.
