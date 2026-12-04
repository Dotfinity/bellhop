# ST-105 — Keep a node stalled inside a SQL Server write from blocking every other node

**Milestone:** M2 · **Epic:** m2-1-0 · **Priority:** must · **Depends on:** ST-055, ST-077, ST-104 · **Kind:** bug

## Context

Found by ST-077, the M2 acceptance run, on SQL Server only.

- **The step.** `NodeFailureTests.AWorkerKilledPausedOrStopped_HandsItsJobsToAnotherNode_AndAStaleRunWritesNothing`, step "Pause a worker past its lease" (SCN-117, INV-128, with SCN-102's recovery). It ran on 2026-12-04 at about 19:56 UTC, on SQL Server 2025 RTM-CU11 (17.0.5065.9, `mcr.microsoft.com/mssql/server:2025-latest`), with DELAYED_DURABILITY DISABLED and READ_COMMITTED_SNAPSHOT off, which is `CREATE DATABASE`'s default. The packages were 1.0.0-rc.1, packed from main 1ae4affd, and LeaseDuration was 10 s.
- **What the step does.** A worker, worker-3 (node `THEARMADA:16696:…`), runs a held job, job 8. The test suspends the whole process (`NtSuspendProcess`), as a long GC pause or a frozen VM would. It then waits for another worker to recover job 8 once the lease ends, and to run attempt 2.
- **What happened.**
  - Just before the suspension, worker-3 had claimed `m2-tick` job 9 (lease to 19:56:36.447) beside job 8 (lease to 19:56:36.418). Job 9's handler ends at once, so its success write was in flight when the process froze.
  - For the whole freeze (91 s, until the test gave up), the other workers got nothing done:
    - worker-1 logged 2081 (lease recovery pass failed), 2132 (recurring trigger failed) and 2143 (retention failed), each with `SqlException: Execution Timeout Expired`;
    - it claimed no job and triggered no occurrence;
    - worker-2 had been killed earlier in the test.
  - Once the test resumed worker-3, it logged 2033 for job 9 ("gave up marking … succeeded … lease has run out"). Within a second, worker-1 recovered job 8 (2080) and claimed job 9's attempt 2, with lease ends at 19:58:07 and 19:58:10. That is about 80 s after job 8's lease ended.
- **Why it is a defect.**
  - Lease recovery exists for a node that "crashed, was cut off from the store or stalled", in 2080's own words.
  - On SQL Server, a node that stalls while one of its write transactions is open holds its locks. Every other node's recovery, claims and triggers then wait on them until their command timeout, and they wait again on every retry, until the stalled node wakes. Recovery of the stalled node's jobs therefore waits for the stall to end, which defeats its purpose. Everything else stops too.
  - The same step passed in ST-077's first SQL Server run, when the freeze missed an open transaction, and in every PostgreSQL and Redis run. Whether PostgreSQL would block if a freeze hit one of its transactions was not tested.
- **What a fixer has.** In ST-077's worktree, `artifacts/st105-evidence-m2-node-failures-sqlserver/`: `record.md` and the JSON logs of worker-1, worker-2, worker-3, the dashboard and the alerts node. The test run's output is `artifacts/st105-evidence-final-sqlserver-m2.log`. No blocking chain (`sys.dm_exec_requests`, `sys.dm_tran_locks`) was captured, and the container was removed.

## Acceptance criteria

- While a node's process is suspended in the middle of any of its write transactions, the other nodes on SQL Server still:
  - recover the jobs whose leases ended, within a lease or two of the end;
  - claim other jobs;
  - trigger recurring jobs that fall due.
  The suspended node's own locked rows may wait; the store as a whole may not.
- A regression test in `tests/Bellhop.SqlServer.Tests` that fails without the fix. It holds a transaction open on one connection, at the point a node's success or claim write would hold it, and shows the other nodes' recovery, claim and trigger still complete.
- ST-077's pause step passes on SQL Server repeatedly (`BELLHOP_ACCEPTANCE=1 BELLHOP_ACCEPTANCE_STORES=SqlServer … --filter-class "*.NodeFailureTests"`).

## Notes

Status: not started

These are leads only; nothing was tried.

- **Capture the blocking chain first.** While a test transaction is held open, read `sys.dm_exec_requests` (`blocking_session_id`, `wait_resource`) and `sys.dm_tran_locks`. That shows which statements of recovery (`RecoverExpiredLeases`), the claim, the recurring trigger and retention wait on which locks of the frozen success write (`MarkJobSucceeded`): its row, a key range, a page, or an escalated lock on `jobs` or `job_transitions`.
- **Recovery already selects with `UPDLOCK, READPAST, ROWLOCK`** (`StoreSql.cs`, `RecoverExpiredLeases`, around line 1165), and so does the claim (around `SqlServerJobStore.cs` line 649). It still timed out, so the wait is elsewhere. Candidates:
  - a later statement of the same pass (the `UPDATE` of the selected jobs, the `job_transitions` insert);
  - a read without READPAST, which under READ_COMMITTED with READ_COMMITTED_SNAPSHOT off waits on the success write's exclusive locks;
  - a key-range or page lock on `job_transitions` or on an index READPAST cannot skip;
  - lock escalation.
  The recurring trigger (2132) and retention (2143) waited too, so look at what all three read in common.
- **What PostgreSQL does differently.** Every claim and recovery statement there locks with `FOR UPDATE SKIP LOCKED` (`Bellhop.PostgreSql/StoreSql.cs`). Under MVCC, plain reads never wait on a writer's row locks, so a frozen transaction holds back only the rows it wrote. On SQL Server only READ_COMMITTED_SNAPSHOT gives readers that, and the store does not require it. ST-055 runs the conformance suite both ways. Consider whether the store should turn it on, require it, or use snapshot reads on its background passes.
- **Bound the wait.** Today a blocked pass waits until its command times out ("Execution Timeout Expired"), then retries into the same wait. A `SET LOCK_TIMEOUT` on background passes, shorter than the lease, would turn that into a quick retried failure. It does not fix the blocking itself.
- **The likely locks of the frozen write.** `MarkJobSucceeded` updates the job's row in `jobs` and inserts its `job_transitions` row, plus whatever it resolves (continuations, keys). Until its transaction ends, it holds exclusive key locks on those rows and their index keys, and intent locks above them.
- **The likely relation to ST-104.** Both are SQL Server lock contention between a job's success write and the other nodes' recovery and recurring writes. A lock order or hint change for one may settle the other, so read ST-104 first.
