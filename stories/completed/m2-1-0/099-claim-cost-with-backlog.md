# ST-099 — Keep the claim's cost flat as the backlog grows

**Milestone:** M2 · **Epic:** m2-1-0 · **Priority:** must · **Depends on:** ST-074 · **Kind:** bug

## Context

ST-074's throughput measure (NFR-7: at least 1,000 no-op jobs per second on the reference machine) gave very different results depending on the backlog. With 2,000 jobs queued (short mode) it ran 183 jobs/s. With 60,000 queued (full mode) it ran 30 jobs/s, and only 19,613 had run when its 660 s wait ended. The numbers are indicative: Docker Desktop, 2 CPUs, PostgreSQL 18 with fsync on.

The slow disk explains a flat cost per job: NFR-5's median enqueue was 4.9 ms. It does not explain a sixfold drop as the queue grows. Something in the claim or the completion costs more per job as the number of enqueued rows grows: a scan, a sort or a lock over the waiting rows. ST-074's Notes ("For the owner", item 3) record the evidence.

ST-075 (query plans) owns NFR-15 and NFR-16 for every cleanup and dashboard query. This story is about the claim path, now, because it decides whether NFR-7 can hold at all.

## Acceptance criteria

- The cause is found and recorded with evidence: the claim's and the completion's EXPLAIN (ANALYZE, BUFFERS) on PostgreSQL with a backlog of 2,000 and of 60,000 enqueued jobs, across several queues and priorities, and the statement that grows.
- The claim's and the completion's cost per job does not grow with the number of enqueued jobs. This is shown by a test that compares the work done (buffers read or statements' plan nodes), not wall time, at two backlog sizes. The test fails without the fix.
- The same check is made on SQL Server and SQLite. Redis's claim (ST-058's ready lists, bounded to 1,000 entries per claim) is checked for the same growth. A store where it does not grow says so in the Notes, with its evidence.
- Any new index or query change goes through each store's migrations (the next free number at the time), and every store's conformance suite stays green.
- ST-074's NFR-7 measure, run once in full mode, shows a steady rate that no longer falls with the backlog. The number stays indicative on this machine.
- ST-075 is told, in its story file's Notes, what this story already covers.

## Notes

Status: done (2026-12-03)

### The cause

The PostgreSQL and SQLite claims picked their job with one statement: the jobs joined to the claim's admitted queues, `ORDER BY a.position, j.priority DESC, j.enqueue_order LIMIT 1`. The first sort key comes from the queue list, so no index gives that order. The planner therefore read every waiting job of the first queue (PostgreSQL) or every waiting job (SQLite) and sorted them, on every claim. The completion, the probes and promotion never grew.

Evidence, with jobs spread over queues q1 to q3 and priorities 0, 5 and 10, after 20 claims and completions through the store. PostgreSQL 18.7, EXPLAIN (ANALYZE, BUFFERS) in rolled-back transactions; buffers are shared hits plus reads:

| Statement | 2,000 enqueued | 60,000 enqueued | After the fix (both sizes) |
|---|---|---|---|
| `ClaimUnthrottledJob` (the claim without throttles, the benchmark's) | 106 | **1,552** | 62 |
| `ClaimJob` (with throttle sets) | 70 | **1,508** | 18 |
| `HasClaimableJob` (idle probe) | 2 | 2 | 2 |
| `TakeConcurrencyLimitsIfLimited` | 2 | 2 | 2 |
| `MarkJobSucceeded` (completion) | 18 | 16 | 16 to 18 |
| `ResolveContinuations` (completion) | 4 | 4 | 4 |
| `LockMemberBatches`, `MoveMemberBatches` (completion) | 0 | 0 | 0 to 4 |
| `PromoteDueJobs` | 2 | 2 | 2 |

- **The plan that grew (60,000):** `Limit → LockRows → Incremental Sort → Nested Loop (admitted queues) → Bitmap Heap Scan on jobs (rows 9,975 × 2 loops) ← Bitmap Index Scan jobs_enqueued (rows 20,000 × 2)`. It read all 20,000 jobs of q1, then the head of q2 to close the sort group, to return one row.
- **After:** `Limit → Nested Loop → Sort (the 3 admitted queues) → per queue: Limit → LockRows → Index Scan jobs_enqueued (queue = q.name), rows 1`.
- **SQLite** (`ClaimCandidate`, `sqlite3_stmt_status`, with ANALYZE): 110,927 VM steps and 1,979 full-scan steps at 2,000; 3,358,927 and 59,979 at 60,000. Plan `SCAN j USING INDEX bellhop_jobs_enqueued_at … USE TEMP B-TREE FOR ORDER BY`. Through the store, without ANALYZE as the store runs it: 2,036 pages per claim at 2,000 and 120,409 at 60,000. After the fix: 227 VM steps and 0 full-scan steps at both sizes, about 40 to 51 pages per claim (B-tree depth), plan `SEARCH j USING INDEX bellhop_jobs_enqueued (queue=? AND namespace=?)`.

This accounts for ST-074's sixfold drop: at 60,000 jobs each claim read and sorted about 20,000 rows of the queue (about 11 ms of server CPU alone on this machine, against about 1.4 ms after the fix).

### What changed

- **PostgreSQL** (`StoreSql.ClaimUnthrottledJob`, `StoreSql.ClaimJob`): the candidate is `FROM (SELECT name, position FROM admitted ORDER BY position) AS a CROSS JOIN LATERAL (SELECT j.id … WHERE j.queue = a.name AND <the same filters> ORDER BY j.priority DESC, j.enqueue_order LIMIT 1 FOR UPDATE OF j SKIP LOCKED) AS pick ORDER BY a.position LIMIT 1`. Each queue is one ordered seek of `jobs_enqueued` or `jobs_enqueued_namespace`, and the first queue that yields a lockable job ends the statement.
- **SQLite** (`SqliteStoreSql.ClaimCandidate`): a `MATERIALIZED` CTE holds, for each admitted queue, a correlated subquery with the same filters and `ORDER BY j.priority DESC, j.enqueue_order LIMIT 1`; the first non-null by position wins.
- **SQL Server:** no change. Its claim already tried the queues in order, one seek each (ST-055). Only a comment that named "PostgreSQL's single ORDER BY" was reworded.
- **No migration.** The per-queue seek uses indexes every store already has (`jobs_enqueued_namespace` and `jobs_enqueued` on PostgreSQL, `{prefix}_jobs_enqueued` on SQLite), so no migration number was taken.

### Decisions

1. **A query change, not an index.** The order the claim needs, led by the claim's own queue list, cannot be stored in an index. Trying the queues in order is the shape SQL Server already had, so the three SQL stores now pick alike.
2. **PostgreSQL locks only the job it claims.** `FOR UPDATE … SKIP LOCKED` is inside the lateral subquery, under its `LIMIT 1`. The `ORDER BY position` inside `a` keeps the sorted queues on the outside of the nested loop, with no Sort above the join, so the outer `LIMIT 1` stops at the first queue with a job. Without that inner ORDER BY the statement locked one job of every later queue too; the lock test (below) fails then. The outer `ORDER BY a.position` alone makes the chosen job right under any plan.
3. **SQLite evaluates every admitted queue's seek, then takes the first.** SQLite cannot know `json_each` returns rows in key order. That costs one seek per queue listed, not per job waiting. `MATERIALIZED` makes each seek run once; inlined, SQLite ran it in both the WHERE and the result (410 against 335 steps). A randomised check of the old and new SQLite statements (400 cases over 4 queues, with priorities, states, namespaces, names, concurrency keys, LongRunning limits, paused and limited queues) gave the same job every time.
4. **Measured by work, at 2,000 and 60,000 enqueued jobs** (Redis at 2,000 and 10,000, below). Each test fails on the old statements, with every statement's numbers and, on PostgreSQL, both plans in its message.
5. **Redis needed no change** (below).

### Tests

Every test carries NFR-7 and its store's TECH item.

- **PostgreSQL** `ClaimCostTests` (Measurements collection):
  - `ClaimingAndCompletingAJob_With60000JobsEnqueued_ReadsAsManyBuffersAsWith2000`: every statement of a claim and a completion, each within 10 buffers. An index that gains a level costs one buffer more per index the statement descends. Autovacuum is off on the test database's two tables, after one `VACUUM (ANALYZE)`, so dead index entries from the warm-up claims do not move the counts with autovacuum's timing. After the fix every statement reads the same number of buffers at both sizes. On the old statements: 91 → 1,538 and 75 → 1,514.
  - `AClaimThatPassesOverAnEmptyQueue_LocksOnlyTheJobItClaims_NotOneOfEachLaterQueue`, for both claim statements. Queues [q1 empty, q2, q3]; another session counts the jobs it can lock with `SKIP LOCKED`, and exactly one is locked.
- **SQLite** `ClaimCostTests`: pages each claim and each completion fetches on the store's pooled connections (`sqlite3_db_status` cache hits and misses, new helper `TestSupport/SqlitePageReads`), within 20 a call; and VM steps of `ClaimCandidate` and `HasClaimableJob`, within 10. No ANALYZE, as the store runs none.
- **SQL Server** `ClaimCostTests`: logical reads per execution of each statement the store ran in the test's database, from `sys.dm_exec_query_stats` after clearing the database's plan cache. The same statements must be measured at both sizes, the pick and the claim's update among them, each within 5 reads.
- **Redis** `ClaimCostTests`: the commands sent and the commands its scripts ran over 20 claims and completions, recorded with MONITOR, and the entries the LRANGE reads asked for; none grows by more than 5 over 20 calls.

### Per store

- **PostgreSQL:** grew, fixed (above).
- **SQLite:** grew, fixed (above).
- **SQL Server: did not grow.** 3,598 logical reads for 20 claims and completions at 2,000 enqueued jobs, 3,789 at 60,000. The pick goes from 6.8 to 9.2 reads a claim and the claim's UPDATE from 17.8 to 19.9, both index depth.
- **Redis: does not grow once each ready list holds more than one read window.** A claim reads the heads of the ready lists, which enqueues fill at the tail (RPUSH) and claims read from the head (LRANGE from 0, at most 100 a read and 1,000 a claim); `claim-job.lua` removes the claimed id with `LREM … 1`, which stops at the head. Over 20 claims and completions the counts were identical at 2,000 and 60,000 (first run of the test) and at 2,000 and 10,000 (the committed test): 40 EVALSHA, 2,120 HMGET, 180 LRANGE asking for 18,000 entries, 40 LREM, 100 ZADD, 100 ZREM, 140 HGET.

### Known limits, not changed here

- **The seek still passes over jobs the filters reject.** The per-queue seek walks, in claim order, past jobs whose name the node does not handle, jobs held back by a full concurrency key or an exhausted rate-limit key, and jobs another claim has locked. Such a backlog at a queue's head still costs per claim, on every SQL store, as before this story and as on SQL Server (ST-055 noted the U locks its pick keeps on those jobs). The tests seed one name, one namespace and no keys.
- **PostgreSQL may seek `jobs_enqueued` (no namespace) and filter on namespace.** With one namespace the planner prefers it. Where another namespace's backlog sits at the head of a shared queue, it would walk past it; with several namespaces in the statistics, `jobs_enqueued_namespace` should be chosen. Not measured.
- **Redis reads more than it uses.** `ReadyLists.NextAsync` reads up to 100 entries of the current list and of every later list in one round trip, and the claim then reads each entry's hash: with 9 lists, 900 entries and about 100 HMGETs a claim. Flat in the backlog, but a fixed cost per claim (For the owner).

### Verified

- **The measure itself:** see "The cause"; the exploration ran on a PostgreSQL 18.7 container of its own, removed afterwards.
- **Fails without the fix:** the PostgreSQL and SQLite cost tests against the statements of 62736086 (numbers above); the lock test fails when the inner `ORDER BY position` is removed (2 rows locked).
- **Targeted runs, one class at a time, one store at a time.**
  - PostgreSQL: ClaimConformanceTests 5/5, ClaimLockingStoreTests 5/5, ClaimByIdStoreTests 22/22, ConcurrencyKeyStoreTests 18/18, RateLimitStoreTests 9/9, ProcessingControlStoreTests 8/8, ThrottleRaceTests 7/7, ThrottleNodeTests 4/4, NamespaceSharedStateStoreTests 3/3, JobLifecycleStoreTests 12/12, ClaimCostTests 3/3.
  - SQLite: SqliteClaimConformanceTests 5/5, HistoryFootprintTests 9/9, RateLimitStoreTests 7/7, SqliteBulkCreateConformanceTests 9/9, SqliteNamespaceConformanceTests 63/63, ClaimCostTests 1/1.
  - SQL Server, with the coordinator's go-ahead: ClaimCostTests 1/1 (10.9 s).
  - Redis: ClaimCostTests 1/1 (46 s at 10,000; 209 s at 60,000).
- **Code review** (`main...HEAD`): no must-fix. Should-fix 1 and 2 and three nits are fixed in their own commits: the SQL Server test compares statement by statement; the SQLite test runs without ANALYZE; the SQLite page counter's return codes and completions are checked; the Redis test is named for what it asserts. Should-fix 3 is recorded under "Known limits", and 4 is these Notes. Left as is: moving the PostgreSQL comment, as it belongs to the block that describes the whole claim; aligning "the whole backlog" in SQLite's comment, which is what SQLite read.
- **Security review** (`main...HEAD`): nothing found. The statements are constant text whose values are all bound parameters; the rest is tests.
- **ST-074's NFR-7 measure, full mode, once** (`bash eng/benchmark.sh full NFR-7` on tip 435b8c9c, with nothing else running; results `artifacts/benchmarks/20261203T154636Z/`; **indicative**, not a result): all 60,000 jobs ran, none twice. The steady rate was **161.5 jobs/s** (47,999 jobs between the 10% and 90% marks in 297.1 s); before the fix ST-074 measured 30.4 jobs/s, and only 19,613 jobs had run when its 660 s wait ended. From the first completion to the last, 60,000 jobs took 366.2 s, 163.8 jobs/s, the same as the steady part: the rate no longer falls as the backlog drains. ST-074's short mode, with 2,000 jobs, ran 183 jobs/s. The verdict is still Fail against 1,000 jobs/s; the number is indicative (Docker Desktop, 2 CPUs, fsync on).
- **Gate** (`bash eng/gate.sh`, tip 37efef13 on main 62736086; log `artifacts/gate-final.log`): 12,488 tests, 12,431 passed, 57 skipped (the existing capability and opt-in skips), 0 failed. It ran this story's four cost tests in every store suite.
- **Every commit builds on its own:** `git rebase main --exec "bash -o pipefail -c 'dotnet build Bellhop.slnx -c Release -m:4 -v q'"`, all 10 commits, 0 warnings and 0 errors (`artifacts/st099-commit-builds.log`).
- **Containers:** none of this story's is left.

### For the owner

1. **NFR-7 on this machine after the fix: 161.5 jobs/s with 60,000 queued, against 1,000.** The rate is now flat with the backlog and close to ST-074's 183 jobs/s with 2,000. What is left is a cost per job, not per backlog: the claim, the completion and their commits on this machine's disk (NFR-5's median enqueue, one commit, was 4.9 ms), at the default concurrency of 2 × 2 processors. The reference run on a GitHub runner (ST-074, For the owner, item 6) will tell how much of the gap is the machine. Closing the gap would need fewer commits per job (claiming or completing several jobs per round trip), which changes the claim's contract: a story of its own if the reference run misses too.
2. **Redis claims read about 900 list entries and 100 job hashes each**, whatever the backlog, with three queues of three priorities. `ReadyLists.NextAsync` reads the head of every later list together with the current one, to save round trips. If NFR-9 or Redis throughput matters, reading the later lists only when the current one runs short would cut that. It is not a growth with the backlog, so it was left.
3. **The known limits above** (passed-over jobs at a queue's head, the namespace index choice) are claim costs that depend on what waits, not on how much. They are for ST-075 or a story of their own if a deployment meets them.

### Where to look hardest

- `src/Bellhop.PostgreSql/StoreSql.cs`, the two `candidate` CTEs: the lock placement inside the lateral subquery and the inner `ORDER BY position`, which keeps the lock to one row.
- `src/Bellhop.Sqlite/SqliteStoreSql.cs` `ClaimCandidate`: the same filters moved into the correlated subquery. The SQLite suite has few claim-order tests of its own, so the equivalence rests mostly on the shared conformance suite and the randomised check.
- The cost tests' slacks (10 buffers, 20 pages, 10 steps, 5 reads, 5 commands) and the PostgreSQL test's autovacuum setting.
