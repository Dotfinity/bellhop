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

Status: done (2026-12-04)

### What the deadlock graphs show

- **Capture.** `SuccessBurstDeadlockTests`' burst (6 plain successes of one node, plus the previous round's occurrence job, beside `RecoverExpiredLeasesAsync` and a recurring trigger, 40 rounds) was run on SQL Server 2025 and the `xml_deadlock_report` events read from `system_health`. The graphs and a summary are in this worktree's `artifacts/st104-deadlocks/` (`graphs3.xml`, 43 deadlocks, and `graphs3-summary.txt`; `graphs1.xml` and `graphs2.xml` are earlier captures of the same burst).
- **Nothing deadlocked on the test databases as they were.** They run with `DELAYED_DURABILITY = FORCED`, which shortens every transaction. On a durable database the burst deadlocked at once.
- **42 of the 43 were the recurring trigger's `GetOpenOccurrences` (the victim) against `MarkJobSucceeded` of an occurrence's job**, in two forms:
  - **Lock order.** The success held X on its job's row and then wanted S on the `recurring_jobs` row, read by `RecordOutcomes`' holder check (`NOT EXISTS (... recurring_jobs AS holder ...)`) when the outcome replaces the name's last one. The trigger held X on that `recurring_jobs` row (its compare-and-set write) and then wanted U on the job's row.
  - **Key lookup.** The trigger found the open occurrences' jobs through the filtered index `jobs_open_occurrence` and looked up each row for its namespace. It held S on the index key while it waited for the row, which the success held X; the success needed X on that index key to move the job out of the filtered index.
- **The 43rd** had three parties: the same pair, plus `GetDueRecurringJobs` (victim) taking the `recurring_jobs_next_run` key and then the row, against `ReplaceRecurringJob` taking the row and then the key. That read is retried at once and holds no lease, so it is left alone (see below).
- **Not reproduced:** a deadlock between plain successes, or one with lease recovery as a party. With full durability, plain-against-plain successes of one node never deadlocked in any capture, and probes showed a plain success is not blocked by other jobs' rows. So the fix covers only what the graphs prove. Whether the incident's plain-success and lease-recovery retries had another cause was left to the acceptance rerun to show. That rerun logged no 4101 at all (see below), so no graphs were captured.

### Root cause and fix

- **Cause.** Two orders of the same two locks (job row and recurring job row) between an outcome write and the trigger, and a trigger that held an index key while it waited. Neither was seen before because the test databases hid it: delayed durability made the transactions too short to overlap.
- **Lock order (`StoreSql.LockOutcomeHolder`).** `MarkSucceeded`, `MarkJobFailed` and `MarkJobCancelled` now lock the occurrence's `recurring_jobs` row (S, `HOLDLOCK, ROWLOCK`) before they touch the job, which is the trigger's order. Plain jobs read one row of `jobs` by its key and skip it. With no recurring job of the name, the range lock keeps one from being added until the write ends, which is what `RecordOutcomes`' holder read decides by.
- **Index key (`GetOpenOccurrences`).** The finding reads `jobs_open_occurrence` alone (`INDEX(jobs_open_occurrence), FORCESEEK`, its filter as the predicate) and the namespace moved to the statement that locks the rows (`UPDLOCK, ROWLOCK`), so the trigger holds no index key while it waits.
- **PostgreSQL and SQLite** are unchanged: only `Bellhop.SqlServer`'s SQL changed. PostgreSQL's MVCC reads never wait on a writer's row locks, and SQLite has one writer.

### The retry budget now

- The store's deadlock retries (`MaxDeadlockAttempts`, 5) are unchanged.
- `ClaimLoop.RecordAsync`: a write still failing when the node's reckoning of the lease runs out no longer gives up at once. It renews the lease once through the store (`RenewLeaseAsync`, which renews an expired lease while the job is still processing under the run's token) and tries again every PollInterval until the renewed lease runs out. So a run whose lease is still live is not abandoned because the store's retries used its time, and the loop stays bounded (at most about two leases) for a store that fails for good.
  - Renewed: event 2019 `JobCompletionLeaseRenewed` (Warning).
  - Refused: the job's history is checked as for a refused write, since a try that threw may have been applied; otherwise 2033 at once.
  - The renewal threw, or did not answer within a lease: it counts as applied (the slot is held for the lease it may have given, as the heartbeat does), event 2048 `JobCompletionLeaseRenewalFailed`, and the write goes on.
- **2033 names its reason:** the worker is stopping; the store no longer holds the job under this run's claim; the write still failed when the lease, renewed once for it, ran out again; or the same after a renewal that failed too.
- The heartbeat is unchanged: it still stops before the outcome write.

### Reproduction and runs

- `tests/Bellhop.SqlServer.Tests/SuccessBurstDeadlockTests.cs`:
  - the burst above on a durable database, asserting no 4101 and every success marked in each round;
  - the success of an occurrence's job against a session standing in for the trigger (holds the recurring job, then locks the job);
  - the trigger's `CreateOccurrenceAsync` against a session standing in for the success (holds the job's row, then moves it out of the filtered index), on 5000 seeded jobs, as on a few rows the old plan scanned instead of looking up.
- **Against the old SQL** (`StoreSql.cs` from c09e4b0d): all three failed. The burst at round 3 and round 4 with a "recurring job write" retried; the success test with "job success" retried; the trigger test with "occurrence create" retried (`artifacts/st104-deadlocks/old-code-run*.log`). The first version of the two targeted tests passed on the old SQL; they were fixed until they failed (commit 9f8060a5).
- **With the fix:** 10 runs in a row passed (`fixed-run-2.log` to `fixed-run-11.log`). Run 1 never started: the container exited while starting, the known start crash.
- **Touched SQL Server classes,** filtered: DeadlockRetryStoreTests, ClaimConformanceTests, ClaimConformanceReadCommittedSnapshotTests, ClaimByIdConformanceTests, ClaimLockingStoreTests, LeaseTokenStoreTests, OccurrenceLockingStoreTests, RecurringTriggerConformanceTests, RecurringHistoryConformanceTests, RecurringDefinitionConformanceTests, ContinuationConformanceTests, ResultConformanceTests, BatchConformanceTests, StoreTransactionDeadlockTests, LoneStatementDeadlockTests, AppLockDeadlockTests, NamespaceConformanceTests and TagSummaryStoreTests: 308 passed (`artifacts/st104-deadlocks/touched-classes.log`).
- **Unit tests** (`ClaimAndRunTests`): the write renewed once and recorded; refused renewal abandoned with its reason; an applied try recognised when the renewal is refused; the two give-up reasons after the renewed lease (renewed, renewal failed with 2048); the stopping reason. The existing tests of the lease and slot (`SuccessWriteThatKeepsFailing_IsGivenUpWhenTheLeaseRunsOut_AndOnlyThenIsTheSlotFree`, `RenewalWhoseAnswerIsLost_CountsAsApplied_...`) pass unchanged.

### Acceptance rerun (criterion 5)

- **Run:** `BELLHOP_ACCEPTANCE=1 BELLHOP_ACCEPTANCE_STORES=SqlServer BELLHOP_PACKAGES_DIR=<worktree>/artifacts/st104-packages dotnet test --project tests/Bellhop.Acceptance.Tests -c Release --no-build -- --filter-class "*.NodeFailureTests"`, on 2026-12-04 at 20:59 UTC. It used SQL Server 2025 RTM-CU11 (17.0.5065.9) and the packages 1.0.0-rc.1, packed from this branch rebased on main 8ebd9baf (tip 071c2981, which has the same code as the final tip apart from the enum fix below). LeaseDuration was 10 s. Result: 2 of 2 passed, in 1 min 50 s (`artifacts/st104-acceptance-sqlserver.log`; records and node logs in `artifacts/acceptance/m2-node-failures-sqlserver/` and `m2-node-kills-sqlserver/`).
- **Graceful stop: PASS.** worker-2 held 5 of the 6 `m2-hold` jobs and was stopped (exit 0; 1026, then 2088 for each of the 5). worker-3 claimed the 5 within 65 ms (20:59:45.904 to .969) and marked all 5 Succeeded within 61 ms (.933 to .994), each at attempt 1, with history Created, Claimed, Shutdown, Claimed, Succeeded.
- **4101 by operation:** none, on any node of either test (worker-1 to 3, dashboard and alerts of the failure test; worker-1 to 6, dashboard and alerts of the kill test). That includes no job success and no lease recovery retries. There was also no 2033, 2019 or 2048. With nothing left to explain, no graphs were captured.
- **Pause a worker past its lease: PASS in this run.** This is the step that is ST-105's known failure on SQL Server. One pass does not show ST-105 is gone; this story does not touch it.
- **What one run shows.** The incident came from one run too, and ST-077's rc.1 run also passed this step with no deadlock. So this rerun agrees with the fix rather than proving it. The proof is `SuccessBurstDeadlockTests`, which fails on the old SQL and passed 10 runs in a row with the fix.

### Gate

- **Gate 1** (`bash eng/gate.sh`, tip f744f94e on main 8ebd9baf, `artifacts/gate-final.log`): 14,586 tests, 14,407 passed, 4 failed, 175 skipped.
  - **This story's: `Packaging.Tests` `EnumRulesTests.EveryEnumUnderSrc_SetsEachMembersValue` and `Bellhop.Tests` `EnumValuesTests.EveryEnumInTheCore_IsPinned`.** The renewal's private enum `ClaimLoop.WriteRenewal` had implicit values and no pin. It is now `Execution/WriteRenewal.cs`, internal, with explicit values, and pinned like the other internal core enums (`NodeState`, `NodeStartupStage`). The fix was folded into the commit that added the enum.
  - **Outside the story, both passing alone:**
    - SQL Server `ClaimCostTests.ClaimingAndCompletingAJob_With60000JobsEnqueued_DoesAsManyLogicalReadsAsWith2000` failed on the claim's `UPDATE … SET state = 2`, with 569 reads at 2,000 and 671 at 60,000, the same numbers as its bugs-to-fix entry. This story does not change the claim. It passed 1 of 1 alone (`artifacts/st104-recheck-ClaimCostTests.log`).
    - `Dashboard.Tests` `ThrottlesPageBrowserTests.TheList_IsReadAgainAsTheOverviewChanges_AtMostOnceEveryFifteenSeconds` failed with Playwright "Cannot fast-forward to the past", matching its bugs-to-fix entry. The class passed 3 of 3 alone (`artifacts/st104-recheck-ThrottlesPageBrowserTests.log`).
- **After the enum fix** (decided with the owner: no second full gate, as the fix changes no behaviour): every commit builds in Release. At the final tip, `Bellhop.Tests` `EnumValuesTests` and `ClaimAndRunTests` passed 36 of 36, and `Packaging.Tests` `EnumRulesTests` passed 2 of 2. The docs event-ID catalogue (`Docs.Tests` `EventIdCatalogueTests`, which had not run since 2048 was added) passed 6 of 6 before the gate and again inside it.

### DELAYED_DURABILITY in the SQL Server tests

- **Where and why.** `tests/Bellhop.SqlServer.Tests/TestSupport/SqlServerServer.CreateDatabaseAsync` sets `DELAYED_DURABILITY = FORCED` on every test database. It came with ST-055 (b31e5162), "as PostgreSQL's server runs with fsync off: no test survives the server, and the run writes far less".
- **What it costs.** Commits return before the log flush, so transactions are much shorter than on a production server, and races between writes that deadlock there pass in the tests. This story's deadlocks never showed until a test asked for a durable database (`CreateDatabaseAsync(durable: true)`, added here).
- **Proposal (not done here).** Keep FORCED for the bulk of the suite, for speed, but run the race and deadlock classes durable: `SuccessBurstDeadlockTests` (done), `DeadlockRetryStoreTests`, `StoreTransactionDeadlockTests`, `LoneStatementDeadlockTests`, `AppLockDeadlockTests`, `OccurrenceLockingStoreTests`, `ClaimLockingStoreTests` and the conformance race suites (claim, recurring trigger, notification evaluation, unique keys). Measure the suite's time both ways before deciding; switching the whole suite is the owner's call.

### Left alone, and where to look hardest

- **Left alone, all retried and holding no lease** (recorded in `stories/bugs-to-fix.md`, "SQL Server: outcome paths that still lock an occurrence's job before its recurring job"):
  - `GetDueRecurringJobs` against `ReplaceRecurringJob` on `recurring_jobs_next_run` (the 43rd graph);
  - `CancelJob` and `RecoverExpiredLeases` still lock the job before `RecordOutcomes` reads the recurring job, so either can cross a trigger the old way when it finishes an occurrence's job. The burst's recovery found nothing expired, so no graph shows it.
- **Side effects of the lock-order fix.** The holder lock also blocks on databases with READ_COMMITTED_SNAPSHOT on, where the old read did not (blocking, no cycle). For a removed name the range lock reaches the next name's row, so that name's trigger waits for the outcome write.
- **ST-105** (a node stalled mid-write blocks the other nodes) is a different cause: other nodes' reads waiting, without READPAST, on a stalled transaction's locks until their command timeout. This change does not widen it. A stalled success of an occurrence's job now holds S on its recurring job from the start of the write, but that name's trigger was already blocked on the job's row.
- **Look hardest at:** the new lock order in `StoreSql.LockOutcomeHolder` against any statement that locks a job and then X on a `recurring_jobs` row (none was found); the plan of `GetOpenOccurrences` (a key lookup would come back silently if the index filter and the predicate ever stop matching, which the third test would catch); and `ClaimLoop.RecordAsync`'s give-up paths and the slot invariant.
