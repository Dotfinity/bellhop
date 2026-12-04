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

Status: done (2026-12-05)

### Lock evidence

A session held the store's own `MarkJobSucceeded` statement open for a recurring occurrence's job, which a node stalled between the statement and its commit would do. The database was durable with READ_COMMITTED_SNAPSHOT off, as `CREATE DATABASE` leaves it. Each pass then ran on another connection, and `sys.dm_exec_requests`, `sys.dm_os_waiting_tasks` and `sys.dm_tran_locks` were read while it waited, with `%%lockres%%` mapping key hashes to rows. The dumps are in the worktree's `artifacts/st105-evidence-base/`, `-warm/` and `-warm2/`, which are gitignored. Each has a `summary.txt`. The waits on main:

- lease recovery's `UPDATE` of the picked jobs: `LCK_M_U` on the stalled row in `jobs_pkey`. This happened only when its plan was compiled on an empty store, as a node's first pass is.
- retention's `TOP (1)` read of a job's last transition: `LCK_M_S` on the stalled job's row in `job_transitions_pkey`.
- the trigger's open occurrence read: `LCK_M_S` on `jobs_pkey`. ST-104 fixed the first statement, and this story fixed the second.
- a claim's count of a limited queue's processing jobs: `LCK_M_S` on the stalled key in `jobs_processing_queue`.
- batch retention and the unroutable marking, which failed in the old-code run below.

### Root cause

These statements join a table variable to `jobs`, `job_transitions`, `batches` or `recurring_outcomes`. Table variable deferred compilation compiles them at first run with the row counts then, so a node's first passes, made while the tables are small, get plans that scan. With READ_COMMITTED_SNAPSHOT off, a scan takes a lock on every row it reads, U for an update and S for a plain read. It therefore waits on any row another transaction holds X, which here is the stalled success's job, its transition and its outcome rows. The plans stay cached, so every later pass scans and waits again until its command times out. That matches ST-077's 2081, 2132 and 2143 timeouts. READPAST in the picks never helped, because the wait came in the statements after the pick.

### Fix

- **FORCESEEK on every store table joined to a table variable on these paths.** The paths are lease recovery, outcome writes (`RecordOutcomes`, `RecordSkipped`), continuation and batch resolution, orphan cancellation, retention, batch retention, promotion, the unroutable marking and return, ST-104's outcome holder lock, and the trigger's open occurrence read. Each statement then touches only the rows it needs.
  - A seek on `recurring_outcomes` under `UPDLOCK, HOLDLOCK` takes one key lock, not range locks over the whole index (`RangeS-U` on the infinity key was seen).
  - The reviewer checked every hint against migrations 0001 to 0005 for error 8622, and every index used is in 0001.
- **The claim's counts under the limits lock.**
  - The count of a queue's and a key's Processing jobs reads its filtered index alone (`INDEX(jobs_processing_queue)`, `INDEX(jobs_processing_concurrency_key)`) with READPAST.
  - The node's LongRunning count seeks its own keys in `jobs_processing_long_running`.
- **No schema change and no new log event.**

### Why nothing is lost, doubled, double-claimed or double-recovered

- Seeks change which rows a statement reads, not what it decides. The picks already passed over the stalled rows with READPAST, so the stalled job is left alone until its write commits or rolls back. The regression test's recovery case shows the next pass then recovers exactly that job, and the job recovered before is not recovered twice.
- **The READPAST counts (INV-107).** INV-107 bounds how many jobs of a queue run at once across all nodes. Under the limits lock no other claim of a limited-queue or keyed job is in flight:
  - `ClaimPicked` is the only write that moves a job into Processing.
  - Every claim of a limited-queue or keyed job holds the limits lock.
  - Limit and pause changes take the controls lock exclusively against the claim's shared one.

  So a key held in those filtered indexes is a job leaving Processing: a success, failure, cancel, release or lease recovery being written. Passing over it counts the job as gone a moment early.
  - If that write rolls back (a deadlock victim, a killed session), the stored count can pass the limit until the write is retried. The jobs running cannot: the job's handler has ended, or its lease has.
  - Writes that keep a job Processing do not hold those keys: lease renewal, the cancel request, progress and tags. `ProcessingCountLockingStoreTests` holds each one open and shows the claim at the limit still waits for nothing and still counts the job. The cancel request writes `state` back to Processing, and holding no key there depends on SQL Server not locking index keys whose value does not change; the test would catch a change.
  - The LongRunning count keeps no READPAST: a node's own claims are not serialized, so passing over keys could undercount there. Its seek reads only the node's own keys.

### Tests and runs

- `StalledSuccessWriteTests` (9 cases: lease recovery, claim with a LongRunning limit, a claim at a queue limit of 1, triggers of other names (one started, one skipped), retention, batch retention, promotion, the unroutable marking, and another success). Every pass first runs once before the stalled node's jobs are stored, so its cached plan is the small-table one. The test then holds the success open and polls until the pass either ends or shows up in `sys.dm_exec_requests` as blocked by the holder. That makes it deterministic, with no timing in the verdict.
- `ProcessingCountLockingStoreTests` (8 cases: renewal, cancel request, progress and tag, each against a queue limit and a concurrency key).
- The old code (main's `StoreSql.cs`, before the rebase) failed 5 of the 8 stalled cases then in the test (lease recovery, limited claim, retention, batch retention, unroutable): `artifacts/st105-oldcode-run.log`.
- With the fix, rebased on main 68a55f32 (ST-104): the two regression classes plus every touched SQL Server class passed 354 of 354. That covers claim (both READ_COMMITTED_SNAPSHOT modes), claim by id, throttle keys, recurring trigger, occurrence locking, recurring history and scale, batch cleanup, batch and continuation conformance, promotion, results, the deadlock tests and the query plan inspection (`artifacts/st105-rebased-run1.log`). Then the two regression classes passed 10 runs in a row, 17 of 17 each (`artifacts/st105-repeat-1.log` … `-10.log`).
- Every commit builds in Release (`git rebase main --exec …`).
- **Gate** (`bash eng/gate.sh`, `artifacts/gate-final.log`): 14,603 tests, of which 13,424 passed, 171 were skipped and 1,008 failed. The failures were all of Bellhop.RedisNotifications.Tests, whose SQL Server container crashed while starting ("Reason: 0x00000002"), the known entry in `stories/bugs-to-fix.md`. That project then passed rerun alone: 1004 passed and 4 skipped (`artifacts/st105-redisnotifications-alone.log`). Bellhop.SqlServer.Tests passed in the gate.
- **Acceptance (ST-077's NodeFailureTests on SQL Server)**, from this branch's packages (1.0.0-rc.1): 3 runs, 2 of 2 passed each, with the pause step taking about 12.2 s. In none of the three did the freeze land inside a write. Worker-3 logged no 2033, only 2020, 2028, 2089 and 2034: it was paused in the handler and released after it resumed. No node logged 2081, 2132, 2143 or a timeout. So these runs pass, but they do not exercise the defect; the harness cannot aim the freeze at a write. The store-level test is the proof. Logs: `artifacts/st105-acceptance-1.log` … `-3.log`, with records in `artifacts/st105-acceptance-N-records/`.

### Not done, for the owner

- **The stalled job's own name still waits at its trigger.** The open occurrence read locks that name's active jobs, and the stalled job is one of them, as PostgreSQL's `FOR UPDATE` waits too. `RecurringTrigger.TriggerDueAsync` triggers due names one at a time, and the stalled name is the most overdue. So while the stall lasts, each trigger pass reaches the other due names a command timeout late. Options: READPAST there with a retry on the next pass, or a short `LOCK_TIMEOUT` on that read.
- **A node stalled inside other writes.**
  - A claim that took the limits app lock holds every other limited or keyed claim. Hints cannot change that.
  - `MarkUnroutableJobs` holds `nodes` under `TABLOCK, HOLDLOCK`, which holds every heartbeat.
  - A stalled success of a batch member that completes its batch X-locks the batch row. Batch retention's candidate read (`LockRemovableBatches`) reads `batches` and the members without READPAST, so it would wait.
  - The test holds only a success write. A short `LOCK_TIMEOUT` on the background passes would bound all of these.
- **Enqueues with a unique key** read `jobs` by `unique_key` with no seek (`CreateJob`'s holder read, and the bulk path's). They could wait on a stalled row the same way. `jobs_unique_key` matches their predicate, so FORCESEEK is available.
- **The claim names its indexes.** Renaming `jobs_processing_queue`, `jobs_processing_concurrency_key` or `jobs_processing_long_running` would fail every claim. The claim's comment says so.

### Where to look hardest

- The READPAST argument above and `ClaimJob`'s comment in `StoreSql.cs`.
- That every FORCESEEK has an index it can seek, for every schema version a store can be on, including a filtered index's predicate repeated in the query.
- The cascade deletes from `jobs` to `job_transitions` and `job_log_lines` cannot take a hint. Only the retention case passing shows they do not scan.
