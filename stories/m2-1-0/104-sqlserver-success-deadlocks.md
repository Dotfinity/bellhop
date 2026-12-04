# ST-104 — Stop concurrent job successes on SQL Server from deadlocking until their runs are lost

**Milestone:** M2 · **Epic:** m2-1-0 · **Priority:** must · **Depends on:** ST-055, ST-077 · **Kind:** bug

## Context

Found by ST-077, the M2 acceptance run, on SQL Server only.

- **The step.** `NodeFailureTests.AWorkerKilledPausedOrStopped_HandsItsJobsToAnotherNode_AndAStaleRunWritesNothing`, step "Stop a worker gracefully under load" (SCN-115, REQ-139, REQ-140). It ran on 2026-12-04 at 18:54 UTC, on SQL Server 2025 RTM-CU11 (17.0.5065.9, `mcr.microsoft.com/mssql/server:2025-latest`), with the packed packages 0.1.0-preview.1 from main d7879bda plus ST-077's tests. LeaseDuration was 10 s.
- **What happened.**
  - worker-3 held 6 `m2-hold` jobs. It was stopped gracefully: 1026, then 2088 and 2095 for each of the 6, so the 6 were handed back with reason Shutdown.
  - worker-1 claimed all 6 within about 20 ms (18:54:57.716 to 18:54:57.737), and their handlers ended at once, so the 6 successes were written at the same moment. Lease recovery and the recurring trigger (`m2-tick`, every 2 s) were writing beside them.
  - worker-1 logged 4101 (SqlServerDeadlockRetried) 30 times. By operation and attempt:
    - job success: 6 at attempt 1, 6 at 2, 5 at 3, 4 at 4;
    - lease recovery: 2 at 1, then one each at 2, 3 and 4;
    - recurring job write: 3 at 1, 1 at 2.
  - For 4 of the 6 jobs (ids 17 to 20 of that run), every one of the store's 5 tries (`MaxDeadlockAttempts`) was a deadlock victim. `ClaimLoop.RecordAsync` then logged 2033 at Error: "gave up marking job … succeeded after 1 tries, because its lease has run out or the worker is stopping". The store's 5 tries, each waiting for SQL Server's deadlock monitor, had outlasted the 10 s lease, so the loop's one try was also its last.
  - The 4 jobs stayed Processing until their leases ended. worker-1 itself then recovered them (2080, Interrupted, at 18:55:14) and ran them again as attempt 2, to Succeeded.
- **Why it is a defect, not the at-least-once window.**
  - Nothing crashed, stalled or lost the store: a burst of 6 completions on one node is ordinary load.
  - The second runs came from the store failing its own success writes, and the counted attempt took one of the job's retries away.
  - The same step, at the same load, gave no deadlock and no second run on PostgreSQL, SQLite or Redis.
  - ST-077's other SQL Server runs gave no deadlock: 12 of 13 M2 classes, and the packed conformance suite (552 passed, 4 skipped).
- **What a fixer has:**
  - The record and the five nodes' JSON logs, kept as ST-077 ran them, are in ST-077's worktree at `artifacts/acceptance/m2-node-failures-sqlserver/`: `record.md`, `worker-1.log` (the 4101s, 2033s and 2080s), `worker-3.log` (the handback) and `settings.json`.
  - The test run's output is `artifacts/st077-sqlserver-m2.log`.
  - No deadlock graph was captured. The run kept only Bellhop's logs, and the container was removed.

## Acceptance criteria

- A worker that writes the successes of several jobs at once on SQL Server, beside lease recovery and recurring triggers, records every success at the first or a later try within the lease. No run is lost to deadlocks, and none runs again.
- Whatever deadlocks remain are retried within the lease: a run whose lease is still live is not abandoned because the store's retries used up its time.
- The 2033 message names the reason it gave up truly. Today it says "its lease has run out or the worker is stopping" when the real cause was the store's deadlock retries taking the lease's time.
- A regression test in `tests/Bellhop.SqlServer.Tests` that fails without the fix: N jobs claimed by one node and succeeded together while lease recovery and a recurring trigger run, on a real SQL Server, with no job ending at attempt 2.
- ST-077's graceful-stop step passes on SQL Server (`BELLHOP_ACCEPTANCE=1 BELLHOP_ACCEPTANCE_STORES=SqlServer … --filter-class "*.NodeFailureTests"`).

## Notes

Status: not started

Leads only; nothing was tried.

- **Get the deadlock graph first.** Read `system_health`'s `xml_deadlock_report`, or turn on trace flag 1222, while the step's burst runs. That shows which statements and which index keys or pages cross: `MarkJobSucceeded` against the other successes, lease recovery (`RecoverExpiredLeases`) and the recurring job write.
- **Lock order.**
  - `SucceedAsync` runs `_sql.MarkJobSucceeded` (`SqlServerJobStore.cs`, around line 781) in one transaction. It updates the job, inserts its transition, and resolves continuations and keys.
  - Check whether successes of different jobs lock shared rows or index ranges in different orders: the transitions table, the continuation and key tables, the queue index on `jobs`.
  - Check whether lease recovery scans `jobs` in an order that crosses them.
- **The retry budget.**
  - `RunAgainAfterDeadlockAsync` retries up to 5 times with no limit tied to the lease.
  - `ClaimLoop.RecordAsync` gives up as soon as `lease.Remaining <= 0` after one failed write.
  - Each deadlock costs up to SQL Server's deadlock-monitor interval (5 s by default, shorter once deadlocks are frequent), so a few deadlocks use up a 10 s lease. The default LeaseDuration is longer, which makes the loss rarer but not impossible.
  - Consider whether renewals continue while the write retries, and whether the retry should stop before the lease ends rather than after.
- **ST-055's deadlock work** (`fix/st-055-deadlocks`, `DeadlockRetryStoreTests`) added the retry. The question here is why six plain successes deadlock at all.
