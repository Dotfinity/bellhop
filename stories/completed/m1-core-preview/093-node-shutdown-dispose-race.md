# ST-093 — Stop a node that the host stops twice, or disposes while it stops, without an ObjectDisposedException

**Milestone:** M1 · **Epic:** m1-core-preview · **Priority:** must · **Depends on:** ST-035 · **Kind:** bug

## Context

`Bellhop.PostgreSql.Tests.GettingStartedTests` failed in 2 of 3 gate runs after ST-037, a different test of the class each time. The failure was not in a test body. It came from the class's `DisposeAsync`, while `WebApplicationFactory` disposed the getting-started application:

> System.ObjectDisposedException : The CancellationTokenSource has been disposed.
> at Bellhop.Nodes.RecurringTriggerDuty.StopAsync … at Bellhop.Nodes.BellhopWorker.StopAsync … at Bellhop.Hosting.BellhopHostedService.StopAsync … at Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory`1.DisposeAsync()

The application is the page's own minimal-hosting Program.cs, which ends in `app.Run()`. `WebApplicationFactory` runs that entry point on a thread of its own, and lets `app.Run()` keep running. Two things then stop the same host at the same time, and each disposes it when its own stop returns. Real hosts can do the same: an application that stops its host itself and is then disposed by its container, or a test or supervisor that stops a host twice.

Every worker loop (the five background duties and the claim loop) cancelled and disposed its token source in `Dispose()`, and cancelled it again in its stop. So a stop that came after the disposal threw. Hosting REQ-27 and REQ-29 must still hold however the host orders its stop and its disposal.

## Acceptance criteria

- A host that stops a running node twice at once gets one stop. The second waits for the first, so the node is not disposed while it still drains. Claiming stops before the node is Draining (REQ-27), the running jobs get ShutdownTimeout (REQ-28), the jobs still running are signalled and handed back (REQ-139, REQ-140), and the node logs NodeStopping, NodeDraining and NodeStopped once each (REQ-29).
- A second stop whose host stops waiting ends only its own wait. The first stop goes on and drains as before.
- A host that disposes the node before it stops it, or while the stop is still running, gets a stop that completes without an exception and leaves the node Stopped. This holds for a node that is running and for one still retrying the store at startup (REQ-55).
- Each worker loop (PromotionDuty, LeaseRecoveryDuty, HeartbeatDuty, RetentionCleanupDuty, RecurringTriggerDuty and ClaimLoop) can be disposed before or during its stop, or stopped twice at once. It ends and makes no further store call, and no call throws.
- `GettingStartedTests` passes in at least ten runs in a row.

## Notes

Status: done (2026-11-21)

### Root cause, as observed

Temporary probes in `BellhopHostedService.StopAsync`, `BellhopWorker.StopAsync`, `RecurringTriggerDuty` and the page's Program.cs, with stack traces, over seven runs of the class. The probes were removed before the fix. The sequence was:

1. The test's `DisposeAsync` calls `WebApplicationFactory.DisposeAsync` → `DeferredHost.StopAsync` → `Host.StopAsync`. That fires ApplicationStopping, then stops the hosted services: **stop A**.
2. ApplicationStopping wakes the entry point's `app.Run()`, which waits in `WaitForShutdownAsync` on its own thread. It calls `Host.StopAsync` too: **stop B**. Both enter `BellhopHostedService.StopAsync` with the node Running.
3. One of them wins `_stopRequested` and goes on to stop claiming. The other takes the "already stopping" branch and calls `BellhopWorker.StopAsync`. Two things can then happen, and both were seen:
   - The worker's own gate (`_running`) is already taken, so the loser returns at once. Its `Host.StopAsync` completes and its caller disposes the host: `WebApplicationFactory` after its stop, or `app.Run()`'s RunAsync in its finally. The disposal reaches every duty's `Dispose()` while the winner is still in `BellhopWorker.StopAsync`. The winner then reaches a duty it has not stopped yet and calls `CancelAsync` on the disposed source: ObjectDisposedException (the stack trace through line 148).
   - Or the loser reaches the worker first and does the drain itself (the trace through line 129). The winner then finds the worker stopped, marks the node Stopped, logs NodeStopped and returns while the drain is still running, and its caller disposes the host under it.
4. The test fails only when the factory's stop is the one that throws. When `app.Run()`'s stop throws, the exception ends the entry point's thread unobserved, so the test passes. That is why the failure was intermittent.

The probes also showed a second hazard in the same code. `CancelAsync` runs the token's callbacks on the thread pool. A source disposed before that work item has started drops its callbacks, so a loop waiting on the token in `Task.Delay` was never woken. `WorkerLoopStopTests.LoopDisposedWhileItStops` hung once without the fix instead of throwing.

### Fix

- **`StopSignal` (src/Bellhop/Nodes)**, used by all six loops and by the hosted service's background start. It wraps the token source. It cancels it once, under a lock, with `CancelAsync`, and every later signal gets the same callbacks' task. Dispose signals too, then disposes the source in a continuation of that task, so a callback is never dropped and the source is never cancelled once disposed. The token is captured when the signal is made, so it stays usable after disposal. This is the pattern `RunTimeout` already used for a run's token (ST-014/ST-017), not a new one.
- **Duties:** `StopAsync` reads the loop and its signal once, signals, and waits for that loop. Only the stop that clears the loop (compare-and-swap) disposes its signal, so a second stop waits for the same loop and never touches a cleared field. `Dispose()` disposes the signal.
- **ClaimLoop:** the same signals for stopping and for the hand-back. The drain's clean-up is guarded by a compare-and-swap on the loop. `Dispose()` now disposes the signals, which before were only cancelled. That is safe for runs still holding the tokens: every use is `IsCancellationRequested`, a token passed to an await, or a linked source, and all of these work on a source that was cancelled before it was disposed. The drain still disposes the slots only when no run is left (ST-017).
- **BellhopHostedService:** `StopAsync` is single-flight. The first call runs the stop. A concurrent or later call waits for that stop's task with its own token. `_stopRequested` is gone, and the old "already stopping" branch with it. A stop that ends while the node is still NotStarted or Starting releases the latch, so a later stop can still stop a node whose start then reached Running.

### Decisions and trade-offs

- **The second stop waits, rather than returning or racing.** Returning early let its caller dispose the node mid-drain, and racing let it take over the drain. Waiting costs the second caller up to the first stop's length, which its own host limit bounds.
- **The second stop does not rethrow the first one's failure.** The first caller reports it to its host. If it were rethrown, a minimal-hosting app would log the same failure twice.
- **A second stop whose own token ends throws OperationCanceledException.** The first stop mostly absorbs its token: the drain hands the jobs back and returns. So under a short host limit, the second `Host.StopAsync` can report a cancellation where it used to return. This is rare, because the second host's limit starts later.
- **One helper type, not six copies.** The bug was one pattern copied into six loops. A second hand-written fix in each would keep that risk. `StopSignal` is internal and holds the cancel-once and dispose-after-callbacks rules in one place.
- **No new log event.** Nothing new is worth an operator's attention: a double stop is now ordinary.
- **Not changed:**
  - `BellhopWorker`'s own `_running` gate. The hosted service is its only caller and is now single-flight.
  - Two concurrent `ClaimLoop.DrainAsync` calls that both pass ShutdownTimeout would each still hand jobs back. That cannot happen through the worker, and only the clean-up is guarded.
  - A `Start` racing the duties' or the claim loop's clean-up could pair an old loop with a new signal. Nothing starts a loop concurrently with its stop.
  - A callback that throws on the first `Dispose` signal leaves a faulted task unobserved, as in `RunTimeout`. The callbacks are the framework's own (`Task.Delay`, `WaitAsync`, the store's cancellation).

### Tests (Req REQ-27, REQ-28, REQ-29, REQ-55, REQ-139, REQ-140)

- `tests/Bellhop.Tests/Hosting/ShutdownOrderTests.cs` holds six tests. The first five fail without the fix, as checked against the reverted source:
  - A second stop during the drain completed at once.
  - A second stop with a cancelled token returned without throwing.
  - Disposing during the stop, while a claim's answer held it, threw ObjectDisposedException.
  - Disposing a running node before its stop threw.
  - Disposing a node still retrying the store before its stop threw.
  - The sixth, a stop before the start leaves a later stop its work, guards the latch release. A review of the first version of the fix found that gap. Without the release, the node stayed Running.
- `tests/Bellhop.Tests/Nodes/WorkerLoopStopTests.cs` runs three theories over the six loops. Without the fix:
  - Disposed before the stop: the five duties throw ObjectDisposedException. ClaimLoop passes, since it only cancelled.
  - Stopped twice at once: the five duties fail (NullReferenceException, or a disposed source). ClaimLoop passes.
  - Disposed while it stops: some duties throw or hang, and which ones varies by run.
- `tests/Bellhop.Tests/Nodes/StopSignalTests.cs` covers the helper directly: signal then dispose while the callbacks run, dispose then signal, double dispose, and the same task for every signal. No test can force the pool to start the callbacks after a disposal, so the dropped-callback case has no deterministic test. The fix makes it impossible by construction: the source is disposed only in a continuation of the cancellation's task.
- `GettingStartedTests.DisposingTheApplication_StopsItsNodeWithoutThrowing_ThoughItsOwnRunStopsTheHostToo` disposes ten copies of the real application. It is probabilistic: without the fix, five copies caught the race in 1 of 4 runs. The deterministic tests above prove each order.

### Verified

- `GettingStartedTests` passed 12 runs in a row after the first version of the fix (6 tests each). On the final code it passed 12 more runs (7 tests each, the new one disposing 10 applications per run), on gate-2's Release build. Before the fix, 5 of 7 runs failed.
- The full gate passed before the review fixes (`artifacts/gate-1.log`: 3883 tests, 0 failed, 23 skipped) and after them (`artifacts/gate-2.log`: 3886 tests, 0 failed, 23 skipped). No known flaky test failed in either run.
- The flaky `RecurringWriteStoreTests.WorkerNodesOnOneDatabase_TriggeringOnSchedule_CreateOneOccurrencePerDueInstant` is not this bug. Its failure is a missing occurrence asserted before the nodes are disposed, at a minute boundary of the store's clock. It is not an exception from a stop.

### Where to look hardest

- `BellhopHostedService.StopAsync`: the latch, its release when the stop finds the node NotStarted or Starting, and that a second stop never rethrows.
- `StopSignal.Dispose`: the source is disposed in a continuation, never inline after a pending `CancelAsync`.
- `ClaimLoop.Dispose` now disposes its signals while runs may still hold their tokens.
