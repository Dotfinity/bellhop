# ST-094 — Make the gate pass on a correct tree: fix the tests that fail intermittently

**Milestone:** M2 · **Epic:** m2-1-0 · **Priority:** must · **Depends on:** ST-043 · **Kind:** bug

## Context

Between ST-037 and ST-043, no gate run on a story branch passed in full. Every run failed a different handful of tests, and each failure passed when its class was rerun alone. Stories were merged by rerunning the failures one by one. That lets a real failure through whenever it looks like the usual noise, and CI will meet the same failures.

The failures fall into three kinds:

1. **Tests that fail alone or on an idle machine.** These are timing races in the test or in the product.
   - `Nodes.UnroutableTests.FailingReturn_LeavesTheNodeAlive_IsWarnedAbout_AndTheJobComesBackOnceItRecovers` fails every time it runs alone. It finds two UnroutableReturnFailed warnings where it expects one, and passes inside its class.
   - `Notifications.NotificationDutyTests.AReloadOfTheConfiguredRules_IsPublishedAtTheNextCheck_…` fails about one run in six, on main too.
   - `Execution.WeightedQueueTests.APausedQueue_GivesItsTurnsToTheOthersByWeight_…` failed once in seven runs alone, with a 30 s timeout.
   - `Scheduling.ValidityWindowTriggerTests.TriggeringNow_BeforeTheWindowStartsOrAfterItEnded_…` found three occurrences where it expects two.
   - `Execution.RetryTests.NothingConfigured_AnAlwaysFailingJob_…` saw OnFailed for attempts 1 and 2 in swapped order.
   - `Nodes.RetentionCleanupTests.WhileMaintenanceIsOn_CleanupStillRemovesExpiredJobs_AndNoJobIsClaimed` found a waiting job Unroutable where it expects Enqueued.
   - `Jobs.ContinuationTests.AnOnFailureContinuationOfAParentThatSucceeds_…` read a log line before it was written.
   - `Execution.CancellationTests.Property_EachRunIsDecidedByExactlyOneRule_…` failed once in a full run.
   - `NotificationLeaseStoreTests.NodesWritingAtRandomMoments_…` failed with seed 13.
   - `PostgreSql.RecurringWriteStoreTests.WorkerNodesOnOneDatabase_TriggeringOnSchedule_CreateOneOccurrencePerDueInstant` misses an occurrence at a minute boundary.
2. **PostgreSQL tests that depend on what the shared server does.**
   - The tests that compare two times read from the database across statements: `JobCountsStoreTests.EmptyStore_CountsEveryStateAsZero_AtTheDatabasesTime` and `OccurrenceStoreTests.TheFirstOccurrence_StartsUnderEveryPolicy_…`. They fail when the Docker clock steps back a few milliseconds.
   - `IdleLoadTests` and `DashboardIdleLoadTests` fail with "pg_stat_statements evicted entries while the test counted" whenever another test run uses the same server.
   - `ThrottleRaceTests.SlotsOfTwoNodesClaimingJobsWithOneKey_…(max: 3)` and `ThrottleNodeTests.TwoNodesRunningJobsWithOneKey_…(max: 2)` assert that a key reaches its Max within a time. Under load, it reached only 2 of 3 holders.
3. **Timeouts of 30–60 s** in many classes, all at once, while several gates ran on one machine. These are not in scope: they come from running gates side by side, which CI does not do. A test from the first two lists that also times out under load is in scope.

A failure in the first list can be a product bug that only shows under some interleavings. The three occurrences where two are expected, the swapped event order and the missed occurrence each read like one.

## Acceptance criteria

- For each test in the first two lists, the Notes record the root cause as observed (in the test, in a test double, or in the product), how it was reproduced, and the fix.
- A cause in the product is fixed in the product, with a regression test that fails without the fix. A test is never loosened to hide a product bug.
- A cause in the test is fixed by making the test deterministic: it waits on the event it asserts instead of on time, drives time with the fake clock, or compares times read in one statement. Retries and longer timeouts are not fixes.
- The pg_stat_statements tests count only their own statements, or tell eviction from a real extra query without failing on eviction alone. They must still fail when the code under test makes an extra query.
- Each fixed test passes 20 runs in a row on its own, and its class passes 5 runs in a row.
- After every fix lands, one full gate on main, with nothing else running on the machine, passes with no failures.

## Notes

Status: done (2026-11-29)

### Outcome

Every failure in the two lists came from a test, a test helper or the test support, never from the product. No product code changed. Each root cause has its own `test:` commit, whose body records the cause, the reproduction and the result. Three tests outside the lists are fixed here too, because the last criterion needs a clean gate. `HttpJobSensitiveHeaderTests` failed in about 4 of 7 full runs during the work. `LeaseRecoveryTests` and `ClaimAndRunTests` each failed once, in the first full gate of this branch.

Most of these tests did not fail on demand. Each cause was proved by injecting a delay or a hold at the point the cause names: in the test, a test double or, temporarily, the product. With the injection the old test failed every time and the fixed test passed. All injections were removed before the commits.

### Root causes and fixes

**Timing inside one process (`Bellhop.Tests`)**

| Test | Cause | Reproduced by | Fix |
|---|---|---|---|
| `Nodes.UnroutableTests.FailingReturn_…` | The once-a-minute re-warn reads the node's clock. `JobNode.RunHeartbeatsAsync` moved that clock 20 s every 2 ms poll, whether or not the duty waited. A cold first failing pass (first exception, first log write, JIT) spanned several intervals, so the second failure came a minute after the first and warned again. | It failed every time alone. A 100 ms sleep in a failing pass's sweep failed the class 3 of 3. | Node c's clock moves one interval only after the duty ends a pass and waits for the next. |
| `Nodes.RetentionCleanupTests.WhileMaintenanceIsOn_…` | The test moved the store clock 31 days while the first heartbeat pass could still run. A sweep after the jump found the node's own heartbeat 31 days old and marked the waiting job Unroutable. | Holding the first sweep (`ObservedStore.HoldSweep`) until the clock moved: Unroutable every time. | Wait until the duty waits for its next heartbeat before moving the clock. |
| `Execution.WeightedQueueTests.APausedQueue_…` | `ClaimOneByOneAsync` counted claims from the count when it began. The worker claims as soon as it starts, so that count was 0 or 1, and at 1, with the job not yet started, it released nothing and waited for a claim that a full slot never makes. | 13 of 30 runs alone, and 10 of 10 with `DOTNET_TieredCompilation=0`. A dump at the timeout showed one claim, nothing released. | The helper takes explicit claim numbers and releases a job only after the previous wait saw it start. |
| `Execution.RetryTests.NothingConfigured_…` | The test required OnFailed in attempt order. No spec promises that: REQ-169 asks for each event once, after its write, and `IJobEvents` says events of one job from different code paths can arrive in either order. | A 300 ms delay in attempt 1's OnFailed observer: 3 of 3. | Wait for all five events and compare them by attempt, each still exactly once. |
| `Jobs.ContinuationTests.AnOnFailureContinuation…` | `ContinuationReporter` logs after the write commits, and the test read the log once the store showed the state. Its sibling `AReleasedContinuation_RunsWithItsParent…` had the same race on ContinuationEnqueued. | A 200 ms wait at the start of `ContinuationReporter.ReportAsync`: both 3 of 3. | Wait for the store state and the log lines asserted. |
| `Execution.CancellationTests.Property_EachRunIsDecidedByExactlyOneRule_…` | The property moved the node clock 5 s every millisecond. A handler that throws once signalled does so in real time, so the next step could pass its 5 s grace period first, and the run was decided by Timeout. Old gate logs show seed 1 case 6 and seed 3 case 8 failing that way. | A 50 ms real delay after the signal in the two throwing handlers: seed 1 failed 3 of 3. | Move to each timeout in turn and wait, with the clock still, until every handler that reacts to its signal has ended. Token-ignoring handlers are still abandoned. |
| `Http.HttpJobSensitiveHeaderTests.ASensitiveHeadersValue_…` (not in the lists) | The claim loop logs JobDeadLettered after the dead-letter write commits, and the test read the log once the store showed DeadLettered. | A 200 ms sleep before the log in `ClaimLoop`: it failed at the log assertion. | Wait for the log line too. |
| `Nodes.LeaseRecoveryTests.FullBatchOfExpiredLeases_…` (not in the lists) | The duty logs each job after the store has moved its batch, and the test counted once the store showed all 1005 moved: 1004 lines were logged. | A 200 ms sleep between the store's answer and the logging: 1000 of 1005. | Wait for the store and the log lines. |
| `Execution.ClaimAndRunTests.SuccessWriteThatKeepsFailing_…` (1 s lease, not in the lists) | The test moved the node clock 1 s every 2 ms from the enqueue. A run that took a few ms to reach its first write found its 1 s lease over when the write failed, and rightly gave up at once, because a later try would come after recovery takes the job. If the run was slower still, recovery took the job while the handler ran. | A 20 ms sleep in the store's first completion call: one call where more are expected. | Enqueue through a client node before the worker starts, whose start claims at once, and keep the clock still until the first write was tried. |
| `Notifications.NotificationDutyTests.AReloadOfTheConfiguredRules_…` | The test started its host itself, so it never waited for the start-up check. When that check was still running, the first `RunChecksAsync(1)` counted it: four checks in all, five otherwise. | 1 in 30 under CPU load. Waiting for the start-up check first: 8 of 8. | The first wait is the wait for the start-up check, as the class's `StartAsync` does. |
| `Scheduling.ValidityWindowTriggerTests.TriggeringNow_…` | The third occurrence was the RunOnce catch-up of 13:00, the last instant in the window. The worker's start-up trigger pass, on the thread pool, read the due jobs after the test had moved the store clock to the next day, so the job was rightly overdue. | Holding the first due read until the clock moved: 5 of 5. | `Schedulers.StartAsync` waits until every node's start-up pass has read the due jobs. This covers every Schedulers test that moves the store clock. |
| `Notifications.NotificationLeaseStoreTests.NodesWritingAtRandomMoments_…` (seed 13) | The shared `NotificationStoreChecks` sorted takes by expiry. A take released at the instant it was taken shares its expiry with the next take, and the ConcurrentBag's order broke the tie. Seed 13 exists only in the in-memory class (seeds 1–20). The PostgreSQL class (seeds 1–3) uses the same check. | Forcing the unlucky tie order: 13 failures in 2,000 runs of seed 13. | Order takes by token, which both stores issue in order. Seed 13 then passed 2,000 runs. |

**PostgreSQL (`Bellhop.PostgreSql.Tests`)**

| Test | Cause | Reproduced by | Fix |
|---|---|---|---|
| `RecurringWriteStoreTests.WorkerNodesOnOneDatabase_…` | An every-minute job due at the start of the test's minute. When the next minute began before the first trigger, the older instant was more than MisfireThreshold late, so it was recorded as missed and RunOnce ran the newer one (REQ-217, REQ-234). No instant was lost: the miss was always recorded. | Waiting before the add until the database clock passed the next minute: 3 of 3. | A daily job at the test's minute, so one instant stays the only one due. It still asserts one occurrence from three nodes. |
| `JobCountsStoreTests.EmptyStore_…`, `OccurrenceStoreTests.TheFirstOccurrence_…` and five more | They bounded a time the store took from `now()` by two reads of the server clock in other statements, 1.5–7 ms apart. A Docker clock stepping back a few ms breaks that bound on a correct store. | A step back could not be caught naturally: 90 s of sampling saw none. A store session `now()` 5 ms behind the test's failed the old bound every time. | `TestSupport/FrozenNow.cs` (moved out of `JobCountsStoreTests`) gives the store's sessions a `now()` the test set, so times compare exactly. Where that would hide two transactions behind one time, the occurrence test also compares the rows' `xmin`. |
| `IdleLoadTests`, `DashboardIdleLoadTests` | Each test already counted only its own role's statements in its own database. The failure was the server-wide eviction counter: a dropped database's entries stay until evicted. One full suite run (993 tests, about 100 entries each) overflows the 50,000 kept, and evicted 29 times. | A baseline full run: 29 evictions, and `BulkRoundTripTests` failed twice the same way. | The suite creates the extension in the maintenance database, and each `TestDatabase` deletes its entries when dropped. A full run with both classes looping beside it: zero evictions. |
| `ThrottleRaceTests.…(max: 3)`, `ThrottleNodeTests.…(max: 2)` | "Some claim saw the key at its Max" held only if keyed runs overlapped by chance. Runs end within milliseconds, and keyed claims are serialized under the limits lock. | Naturally once under load (2 of 3). A 10 ms delay in the audit trigger's commit failed the race test 3 of 3. A 200 ms delay failed the node test 2 of 2. | Runs of the key hold their slots until the audit has seen the key at Max. The node test waits with the nodes' clocks still. Safety assertions are unchanged. |

### Still catching what they are for

- **pg_stat_statements:** with the idle claim's probe sent twice, all three `IdleLoadTests` cases failed (16 polls, bound 9). With the jobs list read twice, `DashboardIdleLoadTests` failed.
- **Throttles:** with `KeyFull` made to refuse a holder below the Max, both throttle tests failed on the new wait.

### Decisions and trade-offs

- **An eviction skips the count test instead of failing it** (`StatementStatistics.ReadAsync`). After the fix, an eviction can come only from another workload on a server given by `BELLHOP_POSTGRES`. Its counts may then be short, which proves nothing either way, and the rule never to pass on an undercount still holds. `DashboardIdleLoadTests` had no eviction check at all before. It has one now.
- **Waits on the asserted event, not on time.** Every fix waits for the log line, the event, the pass or the claim it asserts, or drives the fake clock one step at a time. No timeout was raised, and no retry was added.
- **Notes for the owner, not acted on:**
  - **INV-207 against `DueInstants`.** INV-207 says an instant reached no more than MisfireThreshold after it fell due is on time. `DueInstants` treats every due instant older than the newest as late. The two agree for schedules no more frequent than the threshold. For a more frequent schedule under Skip, the code skips an instant INV-207 calls on time. The REQ-217 F-9 note may intend the code's reading.
  - **A late sweep.** A node whose sweep runs more than NodeLostAfter of store time after its own heartbeat can mark jobs it handles itself Unroutable, and returns them on its next pass. No real store clock moves that far within one pass.

### Verified

- **Each fixed test:** passed 20 runs in a row on its own, and its class passed 5 runs in a row. The exception is the 11 PostgreSQL classes of the clock, eviction and throttle fixes: each passed 4 runs alone. The fifth run was all 11 classes in one process, while a second process ran 203 other store tests against the same server, with zero evictions.
- **Never failed unprovoked here:** `ValidityWindowTriggerTests`, `RecurringWriteStoreTests` and `ThrottleNodeTests`. For these three, the proof rests on the injected reproductions.
- **Each commit:** all build on their own (`git rebase --exec`).
- **First full gate** (`artifacts/gate-final.log` in the branch's worktree): 6286 tests, 8 failed.
  - Two were the races above, in `LeaseRecoveryTests` and `ClaimAndRunTests`, now fixed.
  - Six were unrelated tests that all timed out together, after 56–77 s: `UnhealthyCheckTests`, `ConcurrencyLimitTests`, `ClaimAndRunTests.ResultJob_…`, `ChainTests`, `SharedPrimaryHandlerTests` and `ClaimRaceTests`. Each takes under a second alone, so the whole process was crawling.
  - During that run, a large build of another project was compiling on the same machine.
  - Nothing reproduced the stall: three runs of `Bellhop.Tests` alone, and 18 runs with three copies at once, with and without `DOTNET_ThreadPool_ForceMinWorkerThreads=0x40`, all passed. So thread-pool starvation from the tests' blocking waits (barriers, reset events, `TimeoutTesting`) is not shown to be the cause.
  - It is recorded here as seen and not explained. If it comes back on CI, it is the place to start.
- **Second full gate**, after those two fixes, with no other build or test running (`artifacts/gate-final-2.log`): 6286 tests, 0 failed, 26 skipped. Its tree is the tree merged to main.

### Where to look hardest

- `StatementStatistics.ReadAsync`: skipping on eviction.
- `Schedulers.StartAsync` now waits for every node's start-up pass. It is shared by the whole Scheduling namespace, so a hang there would show up as timeouts across it.
- The throttle tests now hold runs until the audit sees the key at Max. Check that the safety assertions still read every claim.
- The CancellationTests property: it now steps through each timeout, and it should still abandon the handlers that ignore their token.
