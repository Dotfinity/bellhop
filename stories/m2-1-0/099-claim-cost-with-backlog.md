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

Status: not started
