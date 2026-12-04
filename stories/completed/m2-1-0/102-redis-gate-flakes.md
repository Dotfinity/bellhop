# ST-102 — Fix the two Redis tests that still fail under the gate's load

**Milestone:** M2 · **Epic:** m2-1-0 · **Priority:** must · **Depends on:** ST-101 · **Kind:** bug

## Context

Two Redis tests failed in both of ST-076's gates on 2026-12-04, on a branch that touches neither of them, and passed when run alone straight after. One of them, Scn504, ST-101 had fixed earlier the same day, so its fix does not hold under the full gate's load. The owner asked for both to be fixed as one story (2026-12-04). The entries moved here from `stories/bugs-to-fix.md`.

| Test | Failure | Seen in |
|---|---|---|
| `ResetRecoveryScenarioTests.Scn504_ARunKeepsItsConcurrencyKeyHoldAcrossAFlush` | "Expected first to be JobState.Processing because j1's renewal re-created its record before the flag was cleared, but found <null>" (`ResetRecoveryScenarioTests.cs:74`); 43 s in gate 2, against about 12 s alone | ST-067's gate (before ST-101), then ST-076's gates 1 and 2 (after it) |
| `RecurringScaleTests.APoll_ReadsTheNextRunAtSetOnceAsABoundedRange_AndOnlyTheDueDefinitions_WhetherNoneOrSomeAreDue` | The poll returned eleven due definitions, not ten; the eleventh was `tenant-0010/report` (`RecurringScaleTests.cs:35`); 2m12s in gate 2 | ST-076's gates 1 and 2 |

The gate logs: `E:/Projects/bellhop/.claude/worktrees/st-076/artifacts/gate-final.log` and `.../gate-final-2.log`. Bellhop.Redis.Tests took 8m28s in gate 2, about as long as in ST-101's and ST-075's gates. These worktrees sit outside this branch, and nothing should be written there.

**Leads, not established:**
- **Scn504.** ST-101 found that `Pacing.HostsUntilAsync` let the hosts' clocks fall behind the server's on a slow machine, so j1's 3 s lease ended by the server's clock before n1 renewed it. Its fix (743dffab) makes each step move the clocks by at least the real time since the last step. The message is the same, so the same lapse is the first suspect: a host's renewal may still run late, for example when its loop is not scheduled for longer than the lease's margin, or the real time inside one step (the test's reads, the `done` check) is not counted. A different cause with the same symptom is possible. ST-101's Notes record the reproduction it used (700 ms steps).
- **RecurringScaleTests.** The test seeds 1,000 definitions 100 s apart from the store's time plus one hour, then passes the store's time by one hour plus 900 s, a fixed amount. The server's clock runs on in real time meanwhile, so if seeding and the first poll take more than about 100 s, one more definition is due. That matches the 2m12s run and the eleventh name.
- The two may share a pattern with other Redis tests: a fixed amount of store time passed, or a short lease, while the server's real clock runs on. ST-101 searched for some of these (its "Which tests drive the stores' clock now" and cause B); this story's search starts from that list.

## Acceptance criteria

- For each test in the table, the Notes record the root cause as observed, how it was reproduced, and the fix. The reproduction is deterministic: a delay or hold injected at the point the cause names, the ordering forced, or the clocks pinned. Each injection is removed before its commit.
- For Scn504, the Notes say why ST-101's fix did not cover this failure.
- A cause in the product is fixed in the product, with a regression test that fails without the fix. A test is never loosened to hide a product bug.
- A cause in a test is fixed by making the test wait for the state it reads, or by deriving its expectation from the store's clock at the moment it reads. Retries, longer timeouts and skipping are not fixes.
- Other tests with the same cause are found by searching for it, not by waiting for them to fail, and fixed the same way.
- Each fixed test's class passes 10 runs in a row alone, and passes with the injected delay that reproduced its cause.
- After every fix lands, one full gate on the branch passes with no failures in Bellhop.Redis.Tests.

## Notes

Status: done (2026-12-04)

### Outcome

Both failures had causes in the tests, and so did a third test that the search found, each a real-time step the test did not account for while the server's clock ran on. No product code changed. Each cause was proved by injecting a delay where it names: the old code failed with the gate's message, or with the same cause's other symptom where noted, and the fixed code passed under the same delay. Every injection was removed before its commit.

### Root causes and fixes

| Test | Cause | Reproduced by | Fix |
|---|---|---|---|
| `ResetRecoveryScenarioTests.Scn504_ARunKeepsItsConcurrencyKeyHoldAcrossAFlush` | j1's lease of LeaseDuration (3 s) ends by the server's clock, and n1 renews it only as its fake clock passes, every LeaseDuration / 3. The test moved n1's clock only inside its drives. Building and starting n2, a 100 ms delay, the flush and both enqueues ran with no drive, and the drive until the marker was back moved n2 alone. Timed alone, j1's claim to the marker's return takes about 240 ms, and n1 has not yet renewed by then. When those steps took over about two seconds, n1's first renewal after the flush came after j1's lease had ended. Recreate-run rightly refuses a run whose lease has passed (`ARGV[b] <= now`), so the flag cleared with j1's record still gone. | A delay of 3 s after the flush: the gate's exact message. A delay of 2.8 s before n2's start: the same lapse's other symptom, "j2 is never claimed beside j1, but found Succeeded", since j1's hold was not re-created. | `Pacing.HostsWhileAsync` runs the test's own work while moving the hosts' clocks (6983b103). n1 is driven through n2's start, the flush and the enqueues, and the wait for the marker. n2 is built before j1 is claimed (2108c44c, a review finding). The 100 ms delay is gone. It passed with each delay in place, and with 8 s at either point. |
| `RecurringScaleTests.APoll_ReadsTheNextRunAtSetOnceAsABoundedRange_AndOnlyTheDueDefinitions_WhetherNoneOrSomeAreDue` | The story's lead was right. The test seeds 1,000 definitions 100 s apart from the store's time plus one hour, then passed a fixed hour and 900 s. The server's clock ran on while the definitions were written, so a seeding over 100 s made the eleventh definition due. Seeding takes about 2.5 s alone; the gate's run took 2m12s. | A delay of 101 s after seeding: the gate's exact message, with tenant-0010/report the eleventh. | The time passed is measured from the store's time read after seeding, to halfway between the tenth definition and the eleventh (cf82fbdd). It passed with the 101 s delay. |

### Why ST-101's fix did not cover Scn504

ST-101 found the same lapse and fixed its cause inside a drive: `Pacing.HostsUntilAsync` now moves the clocks by at least the real time since the last step (743dffab). That counts real time only between steps of one drive. The stopwatch starts when a drive starts, so the real time between two drives is not counted, and a drive that leaves n1 out does not move n1's clock at all. The steps outside n1's drives were each a few milliseconds alone, so the fix passed every check ST-101 made. Its reproduction slowed the steps inside a drive (700 ms each), which this gap does not depend on.

ST-101 also read the gate's 40 s as a sign that the whole run was slow. A failing Scn504 takes about 37 s however fast it is: n1's shutdown waits about 30 s for the held run, which the failure never releases. The gate's 43 s means about 13 s before the failure, against about 3.5 s alone.

### Same causes elsewhere

The search covered `Bellhop.Redis.Tests` and `Bellhop.RedisNotifications.Tests`.

- **A host left undriven while it holds a short lease that must survive.** Every test that runs a `RedisHost` with LeaseDuration lowered (FlushallScenarioTests, ReconcilingHealthTests, ReconcilingHostTests, ResetHealthTests, ResetRecoveryScenarioTests, ResetScenarioTests, SentinelFailoverWorkTests) was read. So was every drive that moves only some of a test's hosts. Scn504 is the only one whose check needs a lease to stay alive across a step the test takes in real time:
  - Scn510's host test wants its lease to end.
  - ReconcilingHost's every-slot-busy case holds a 1 s lease through undriven steps. Renew-lease renews a lapsed lease while the record is there, and with PollInterval at a day no recovery pass takes it, so ST-101's analysis stands.
  - SentinelFailoverWorkTests holds a run with a 3 s lease through the failover. It asserts nothing of that run.
  - The other host tests hold no run across a step. Their jobs finish at once.
  - `ResetNode`-driven tests renew by explicit calls, with leases of minutes, or a lapse on purpose (Scn510).
- **A fixed amount of store time passed after real-time work, with an upper bound.** Every `PassTime` and every read of the store's or server's time in those projects was read. RecurringScale is the only one with load-dependent work (1,000 writes) inside its window. StaleNodeTests' theory is below. The others are lower bounds, or windows of a minute or more over a few calls:
  - StaleNodeTests' first case: 4 minutes within 5.
  - Its heartbeat loop: 20 s within 60.
  - JobListReadTests' scheduling lag: under 13 minutes after 12.
  - The retention and cleanup tests: lower bounds, or a day.
- **Fixed by the search: `StaleNodeTests.WithStaleNodeAgeNotConfigured_ANodeIsKeptUpToThreeHeartbeatIntervals_AndRemovedPastThem`** (both rows). It passed a fixed `age - 1` s after a heartbeat. Then it required the node kept through the next heartbeat's removal and a `GetNodesAsync`, up to three calls later, while the server's clock ran on. The margin was one second.
  - Reproduced by a delay of 1.5 s after that pass: "Expected {"node-remover"} to contain "node-lost" because 59 seconds is within 60", in both rows.
  - Fix (83ac16d7, the bracketing pattern of ST-101's `StoreTimeWindow`, as the coordinator asked):
    - Each kept or removed check reads the store's time just before and just after its call. It derives its expectation from that bracket and the heartbeat's time, which it reads from the registry.
    - The node must be kept when the call came no later than the heartbeat plus the age. It must be gone when the call came after. Either outcome is accepted only when the bracket spans that instant.
    - The passes are unchanged, a second inside the age and a second past it, so a quick run still checks both sides of the boundary.
  - It passed with the 1.5 s delay in place.
  - The class's other tests keep margins of a minute or more.

### Decisions and trade-offs

- **Either node may detect the flush now.** SCN-504's first step says n2 detects. The old test leaned that way by driving n2 alone, which is what let j1's lease lapse. A test cannot keep n1 renewing and also stop n1's renewal from reading the missing marker first. The checks did not change and did not need a particular detector: one StoreWasReset across both nodes, j1 re-created by n1's renewal, j2 never claimed, nothing claimed before reset + LeaseDuration. The review agreed (finding 2).
- **`HostsWhileAsync` wraps `HostsUntilAsync`; it is not a second pacing loop.** The action runs on `Task.Run`, since a host's start does synchronous work before its first await. On a drive's timeout the action is left running; that path is already a failure. The review accepted this (finding 5).
- **The RecurringScale poll lands halfway, 50 s before the eleventh definition.** The review noted that a target just past the tenth would leave 99 s (finding 4, optional). 50 s for one recorded call is ample, and halfway reads more plainly, so it is unchanged.

### Verified

- **Reproductions:** on the old code and on the fixed code, Release, one test per invocation. Logs in this worktree's `artifacts/`: `st102-inject-old-Scn504-start.log`, `st102-inject-fixed-Scn504-{start,flush}.log`, `st102-inject-fixed-Scn504-{start,flush}-8s.log`, `st102-inject-old-RecurringScaleTests.log`, `st102-inject-fixed-RecurringScaleTests.log`, `st102-inject-old-StaleNodeTests.log` and `st102-inject-fixed-StaleNodeTests.log`. The old code's 3 s flush run (36.9 s, the gate's message) was read from the console and not kept.
- **10 runs in a row, each class alone, injections removed:**
  - `ResetRecoveryScenarioTests` (7 tests): 10 of 10 at 6983b103 (`artifacts/st102-runs-ResetRecoveryScenarioTests.log`), and 10 of 10 again at 2108c44c (`…-2.log`).
  - `RecurringScaleTests`: 10 of 10 (`artifacts/st102-runs-RecurringScaleTests.log`).
  - `StaleNodeTests` (7 tests): 10 of 10 at 83ac16d7 (`artifacts/st102-runs-StaleNodeTests.log`).
- **Every commit builds:** `git rebase main --exec` with a Release build built every commit with no warnings or errors: 3 of 3 before the gate (`artifacts/st102-rebase-exec.log`), and 4 of 4 after the StaleNodeTests fix (`artifacts/st102-rebase-exec-2.log`). The bugs-to-fix commit changes only that file.
- **Review:** the dotnet-code-reviewer read main...HEAD. Finding 1 (n2 built after j1's claim) has its own commit. Findings 2, 4 and 5 are recorded above. Finding 3 was these Notes, and finding 6 asked for no change. The StaleNodeTests fix came after the review, at the coordinator's direction.
- **Full gate:** one gate ran, at 2108c44c, before the StaleNodeTests fix (`artifacts/gate-final.log`). It ran 14,496 tests: 14,429 passed, 65 skipped, 2 failed. Bellhop.Redis.Tests passed in full (8m56s), Scn504 and RecurringScaleTests among it. Both failures are outside this story, and both are recorded in bugs-to-fix (10ea42e2).
  - Docs `HealthEndpointsTests.WithTheStoreReachable_ReadinessPasses_AndReportsHealthyFromItsThirdPassingRun` failed for the third time under a gate's load. The class passed alone, 2/2.
  - SQL Server `ClaimCostTests.ClaimingAndCompletingAJob_With60000JobsEnqueued_DoesAsManyLogicalReadsAsWith2000` was new. Its rerun alone first hit a container start crash; the retry passed, 1/1, and no SQL Server container was left.
- **The Redis project, not the gate, at 83ac16d7:** by the coordinator's decision, no second gate ran after the StaleNodeTests fix. Instead the whole of Bellhop.Redis.Tests ran once at 83ac16d7, unfiltered: 1,981 tests, 1,972 passed, 9 skipped, 0 failed (`artifacts/st102-redis-project-83ac16d7.log`).
- **For the owner:** the dotnet-code-reviewer sub-agent wrote a memory note under `.claude/agent-memory/dotnet-code-reviewer/` (`project_redis_pacing_review_checks.md` and an index line in `MEMORY.md`). It was not asked to. The coordinator is raising it with the owner, and this story left it alone.

### Where to look hardest

- **What Scn504 still depends on.** n1's clock now moves through every step, but its renewal still has to reach the server within about two seconds of the one before. A stall of the whole test process that long would still lapse the lease. No test that keeps LeaseDuration at a few seconds can rule that out. It is the residue ST-101's notes already accepted.
- **`StaleNodeTests.KeptUntil` accepts either outcome when a call's bracket spans the age's end.** That can happen only when the passes land within a call's own time of the end. Both passes are a second away, so a run would have to be slow enough to stretch one call past a second.
- **Scn504 no longer prefers n2 as the detector.** See Decisions.
