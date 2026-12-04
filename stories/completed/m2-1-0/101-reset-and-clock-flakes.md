# ST-101 — Fix the Redis reset tests and the SQL Server clock checks that fail intermittently

**Milestone:** M2 · **Epic:** m2-1-0 · **Priority:** must · **Depends on:** ST-060, ST-061 · **Kind:** bug

## Context

Seven tests have each failed in a gate on a branch that does not touch their area, then passed again. They fall into two groups, and each group looks like one cause. The owner asked for them to be fixed as one story before the 1.0 release (2026-12-04). The entries moved here from `stories/bugs-to-fix.md`.

**Redis reset and reconciliation tests.** These run against a real Redis container and wait in real time for reset detection, re-registration and reconciliation (ST-060, ST-061).

| Test | Failure | Seen in |
|---|---|---|
| `GenerationPropertyTests.RandomRuns_ReportOneResetPerDetectedLoss_AndNoneWithout_AndAdvanceOnlyUnflaggedValuesOnce(loss: "flush")` | Unknown: the output was not kept, so the message and the seed are lost | a filtered run in ST-060's review fixes, 2026-12-02, just after 28209338 |
| `ReconcilingHostTests.AfterAFlush_AWorkerReseedsItsRecurringJobsAndRegistration_ClearsTheFlag_AndClaimsAgain` | "Expected (store.GetNodesAsync(Ct)) to contain a single item, but the collection is empty" (`ReconcilingHostTests.cs:105`): the registration was not back when the test read the nodes | ST-074's gate, 2026-12-03 |
| `ReconcilingHostTests.AWorkerWithEverySlotBusy_WritesAMissingMarker_AtItsNextLeaseRenewal` | "Expected Writer(lines)[0] to be the same string because with no slot free the lease renewal is the read that finds the marker missing": the first marker write was `end-runs`, not `renew-lease` (`ReconcilingHostTests.cs:69`) | ST-074's gate and ST-068's gate, 2026-12-03 |
| `FlushallScenarioTests.Scn500_FlushallIsDetected_AndRecurringJobsComeBack` | "Expected acknowledged.Select(r => r.Status) to be equal to {Degraded, Degraded, Healthy} because the node recovers through HealthyAfterPasses passing runs, but {Unhealthy, Unhealthy, Unhealthy} differs at index 0" (`FlushallScenarioTests.cs:100`) | ST-072's gate, 2026-12-03 |
| `ResetRecoveryScenarioTests.Scn504_ARunKeepsItsConcurrencyKeyHoldAcrossAFlush` | "Expected first to be JobState.Processing because j1's renewal re-created its record before the flag was cleared, but found <null>" | ST-067's gate, 2026-12-04 |

**SQL Server conformance checks against the store's real clock.** The SQL Server store reads `SYSUTCDATETIME()`; `PassTimeAsync` moves an offset, not that clock.

| Test | Failure | Seen in |
|---|---|---|
| `JobLogConformanceTests.SetJobProgress_StoresTheFractionMessageAttemptAndTheStoresTime_EachReportReplacingTheLast_AndRefusesInvalidValues` | "Expected second.ReportedAt to be after <2026-12-03 18:14:20.6419476 +0h> because each report is stored with the store's time when it is made, but it was <2026-12-03 18:14:20.6419476 +0h>" | ST-100's gate, 2026-12-03 |
| `PromotionConformanceReadCommittedSnapshotTests.RacingPromotions_MoveEachDueJobOnce_AndEachReportsTheJobStillAhead` | "Expected time to be greater than or equal to 23h, 43m, 36s, 568ms and 365.0µs because round 7: only job 0000000000000000001 is still ahead, but found 23h, 43m, 36s, 561ms and 6.2µs": about 7.4 ms short | ST-067's gate, 2026-12-04 |

The gate logs: `E:/Projects/bellhop/.claude/worktrees/st-074/artifacts/gate-final.log`, `.../st-068/artifacts/gate-final.log`, `.../st-072/artifacts/gate-final.log`, `.../st-067/artifacts/gate-final.log` and `.../st-100/artifacts/gate-final.log`. These worktrees sit outside this branch, and nothing should be written there.

**Leads, not established:**
- None of the branches whose gates failed changed Redis reset, reconciliation, health or lease code, or SQL Server job progress or promotion.
- ReconcilingHost line 105: the test may wait for the flag to clear, which can come before the re-registration it then reads.
- ReconcilingHost line 69: a held run may end (its hold released, or a timeout) before the lease renewal the test waits for. An earlier cause of this test's failure was fixed in ST-060 (62c0bc02). This is a different ordering.
- Scn500: what kept the node Unhealthy rather than Degraded after the acknowledgement is unknown: the store's state, a failed check, or the order of the health passes.
- GenerationProperty: only the per-seed reset count names its seed. A timeout inside a run and the coverage checks after the loop do not, so a failure cannot be replayed.
- SetJobProgress: two reports in a row can read the same `SYSUTCDATETIME()`, and the check requires strictly later times. That may be the check's assumption rather than the store. Compare it with the store's declared `TimeResolution`.
- RacingPromotions: 7.4 ms is coarser than `datetime2`'s precision. So the cause may not be resolution: two clocks may be mixed (the test's expectation and the store's reading), or the promotion's lookahead may be measured from a different instant than the check assumes.

A cause in the product is possible in either group: for example, health that stays Unhealthy after a reset is acknowledged, or a promotion that reports a next-due time later than the job's due time. The specs decide which reading is right.

## Acceptance criteria

- For each test in the tables, the Notes record the root cause as observed, how it was reproduced, and the fix. The reproduction is deterministic: a delay or hold injected at the point the cause names, the ordering forced, or the clocks pinned. Each injection is removed before its commit.
- A cause in the product is fixed in the product, with a regression test that fails without the fix. A test is never loosened to hide a product bug.
- A cause in a test is fixed by making the test wait for the state it reads, or by stating in the check the ordering or precision the store actually promises. A conformance check that changes says why in the Notes, and it still passes on every store. Retries, longer timeouts and skipping on one store are not fixes.
- `GenerationPropertyTests` names the seed in every failure, so any failure can be replayed.
- Other tests with the same cause are found by searching for it, not by waiting for them to fail, and fixed the same way.
- Each fixed Redis test's class passes 10 runs in a row, and each fixed SQL Server check's class passes 10 runs in a row. Where the cause is ordering, the reproduction that forces it passes after the fix.
- Only one SQL Server container runs at a time, and each is removed after its run.
- After every fix lands, one full gate on the branch passes with no failures.

## Notes

Status: done (2026-12-04)

### Outcome

The seven failures had five causes. The story's first gate failed two more Redis tests, and ST-075's gate a third, which had two causes of their own. All seven causes are in the tests or the conformance checks. No product code changed. One case, the GenerationProperty flush case, has no proven root cause: it did not fail again in 30 runs, and reading the code found no flush-only path, as in ST-060. What landed for it is the story's must, that every failure names its seed. The other six were each proved by forcing the cause: a delay or hold injected where the cause names, or the store's clock pinned or stepped back. With the injection, the old code failed with the gate's message, or with the same cause's other symptom where noted. The fixed code passed under the same injection. Every injection was removed before its commit.

- **Two SQL Server clock causes, both in the checks.**
  - `SetJobProgress` compared a time read before `PassTimeAsync` with one read after it, which the suite's own rule forbids.
  - The racing promotion check, like every frozen-time check that bounds a call's time by readings in other calls, assumed SQL Server's clock never steps back. It does, and `FreezeTimeAsync` cannot stop it. `ConformanceStore.ClockStepBack` lets an adapter declare how far.
- **Three Redis causes, all in the tests.** Each is a mismatch between the test's fake node clock and the server's real clock.
  - A registration aged out of `GetNodesAsync` once the test stopped moving the node's clock (ReconcilingHost line 105, Scn500).
  - A short lease lapsed by the server's clock because the test moved the node's clock slower than real time (ReconcilingHost line 69, Scn504).
- **Two more Redis causes, both in the tests, from three later gate failures.** Two failed in this story's first gate, and `MarkerAdvanceTests`' ready-worker case in ST-075's. Searching for the causes found eight more tests with the same shapes. Ten of the eleven were proved by forcing.
  - A test waited for a state, then at once asserted a log line the node writes after that state changes (ResetHealthTests' acknowledged case, and five more). The product's order is right: a node changes its state, then logs it.
  - A test's real-time steps had to land inside a wait of one to three seconds on the server's clock: the reconciliation's wait (Scn509, and three more in `ReconciliationWaitTests`) or the marker's advance interval (`MarkerAdvanceTests`, ST-075's failure).

Each cause has its own commit, whose body records the cause, the reproduction and the result. The review's findings have commits of their own.

### Root causes and fixes

| Test | Cause | Reproduced by | Fix |
|---|---|---|---|
| `JobLogConformanceTests.SetJobProgress_…` (SQL Server) | The check compared the second report's time with the first's as read before `PassTimeAsync`. The SQL Server adapter passes time by moving stored times back, and `SYSUTCDATETIME()` moves in ticks of about 4 ms, so both reports could carry the same time. | Pinning the stored `progress_at` to a fixed time in `StoreSql` (a temporary hook): the old check failed with the gate's message, and the fixed check passed. | The check reads the first report again after the pass (3cd764d8). This is the rule `ConformanceStore` already states. It still fails a store that keeps the first report's time. |
| `PromotionConformanceReadCommittedSnapshotTests.RacingPromotions_…` (SQL Server) | `SYSUTCDATETIME()` cannot be frozen for a session. A probe of 72,151 reads on the test container, over eight sessions, found these numbers. It moves in ticks of 4.0–4.1 ms (median 4.0958 ms). About every 30 s (09:17:23, 09:17:53, 09:18:23) it steps back 11.7–17.2 ms in every session at once, and 20.6 ms under load. The racing check bounds the promotion's time by the store's times read just before and just after it in other calls. A step back on either side moved the call's time past one edge: the gate was 7.4 ms short of the lower bound. | Making the adapter's `GetUtcNowAsync` and due-delivery query read 20 ms back. With no allowance, 27 of the 137 tests in the five affected SQL Server classes failed, the racing check's lower bound among them, in the gate's shape. With the allowance, 137 of 137 passed. | `ConformanceStore.ClockStepBack` (bce8b999), zero by default. The frozen-time checks that bound a call's time by readings in other calls widen both edges by it through one helper, `StoreTimeWindow`. The look-ahead check reaches that much further, and a free lease's take may be stamped that much earlier. The checks that read as due what an earlier call made due at once first pass that much time (`StepBackPass`). Bounds within one call stay exact. The SQL Server adapter declares 1 s, the same constant as the extra time its `PassTimeAsync` already moved stored times back. |
| `ReconcilingHostTests.AfterAFlush_…` (line 105) | `GetNodesAsync` leaves out a registration older than StaleNodeAge by the server's clock. That is LeaseDuration, 1 s, here. Once the test stopped moving the node's clock no heartbeat came, and on a slow machine the registration aged out before the read. The story's lead was wrong: the flag clears only after the heartbeat that re-registers. | A delay of 1.5 s before the read: "the collection is empty", every time. | The check reads the registry's sorted set itself, which shows that the worker registered again whatever its age (fe4d53c0). It passed with the delay in place. |
| `ReconcilingHostTests.AWorkerWithEverySlotBusy_…` (line 69) | `StepUntilMarkerAsync` waits up to 250 ms of real time after each 200 ms step, so the node's clock runs at about a fifth of the server's. The held job's 1 s lease, which ends by the server's clock, could end before its renewal fell due by the node's. A lease-recovery pass in between then ran `end-runs`, which read the missing marker first. | Holding the lease 1.2 s past its end, with a barrier that let the renewal through only after a recovery pass: "end-runs". | `PollInterval` of a day, so no recovery pass runs after the one at start. The enqueue still wakes the claim, as in `WakeupTests` (385f552a). Under the forced lapse (the 1.2 s hold, without the barrier) it passed 5 of 5. With the barrier in place the fixed code never runs a recovery pass, so the barrier never releases and the run cannot finish. That is the point of the fix, not a gap. |
| `FlushallScenarioTests.Scn500_…` | The same staleness as line 105, through the health check, which counts worker nodes from `GetNodesAsync`. After the drive, six health runs and an acknowledgement ran in real time with no heartbeat. With LeaseDuration 3 s, StaleNodeAge is 3 s, so a slow series found no worker node, and every run was Unhealthy on MinNodesAlive. Dropping a silent node after StaleNodeAge, sooner than NodeLostAfter, is specified (REQ-515, REQ-533 notes it). | A delay of 3.5 s before the acknowledged runs: `{Unhealthy, Unhealthy, Unhealthy}`, the gate's message, with "0 worker nodes have sent a heartbeat within 00:05:00". | StaleNodeAge set to NodeLostAfter, as `ResetHealthTests` already did for the same reason in bf68323b (7acf55cb). It passed with the delay. |
| `ResetRecoveryScenarioTests.Scn504_…` | `Pacing.HostsUntilAsync` moved the hosts' clocks 200 ms per step, with the test's reads and 20 ms between steps. On a slow machine (the gate's run took 40 s, against 12 s alone) the hosts' clocks ran at under a third of real speed. j1's 3 s lease then ended by the server's clock before n1 renewed it, and recreate-run rightly refuses a run whose lease has passed. j1's record stayed erased when the flag cleared. | Each step taking 700 ms. Checking j1 before j2 gave the gate's exact message in 41 s. In the test's own order, it failed on the same lapse's next symptom: with j1 not re-created, tenant42 was free and j2 ran. | A step moves the clocks by 200 ms, or by the real time since the last step when that is longer (743dffab). This changes nothing while steps are quick. With 700 ms steps, all 15 tests of the three classes that use `Pacing` passed; with the fixed step, Scn504 failed. |
| `GenerationPropertyTests.RandomRuns_…(loss: "flush")` | **Not found.** The output of the one failure, in ST-060, was lost. Reading the reset, join and clear paths again, and every claim path, which always reads the marker, found no flush-only path to zero or two resets. That matches ST-060's reading. | Not reproduced: the theory passed 30 runs in a row, all three rows each time, under the load of the other runs. | Every failure now names its seed (8623b22d). A failure inside a run, timeouts and store errors included, is rethrown as "Seed N, step S (action): …". The reset count names its seed. The checks after the loops name the seeds they cover. An injected failure at seed 23, step 7 reported "Seed 23, step 7 (re-seeded pass of …)" in all three rows. |

**The later gates' failures and the tests with the same causes.** The injections were sleeps in the product's code (a `Thread.Sleep` before each log line named below) or a delay in the test (a `Task.Delay` where named). Each ran on the old code first, then on the fixed code, and was removed before the commits.

*A wait for a state, then an assertion on a log line written after it.*

| Test | Cause | Reproduced by | Fix |
|---|---|---|---|
| `ResetHealthTests.WithNoRunningNodeThatRemembersTheReset_NothingWritesADeletedRecordBack("acknowledged")`, line 173 (the gate's failure) | The test waited until `RememberedReset` was null, then asserted StoreResetAcknowledged. `CheckResetRecordAsync` forgets the reset (`ForgetReset`) and only then logs it. | A sleep of 1 s between `ForgetReset` and the log: the gate's exact message. | The test waits for the log line, then asserts that it is single and that the reset is forgotten. |
| `ResetHealthTests.ANodeThatRemembersTheReset_WritesADeletedRecordBackAtItsHeartbeat_AndTheNodeStaysDegraded`, line 131 | The test waited for the record to be back in Redis, then asserted StoreResetRecordRestored, which the node logs after the script's reply. | A sleep of 2 s before that log: "Expected host.Logged("StoreResetRecordRestored") not to be empty." | The test waits for the log line. The record is back before it. |
| `ReconcilingHostTests.AnIdleWorker_WritesAMissingMarker_WithinOnePollInterval`, line 44, and `AWorkerWithEverySlotBusy_WritesAMissingMarker_AtItsNextLeaseRenewal`, line 77 | `StepUntilMarkerAsync` returns once the marker is back in Redis. The call that wrote it logs StoreWasReset after its reply is in. | A sleep of 1 s before the reset's log lines in `RedisGeneration.Observe`: "Expected host.Logged("StoreWasReset") to contain a single item…, but the collection is empty", in both. | After the recording, the test waits for StoreWasReset without moving the clock. The clock-distance and writer checks are unchanged. |
| `FlushallScenarioTests.Scn500_FlushallIsDetected_AndRecurringJobsComeBack`, line 90 | The test waited for the job to succeed. The store becomes Ready before `RedisGeneration.Finish` logs StoreReconciled, so another of the node's loops can claim and run the job first. | A sleep of 1 s before StoreReconciled in `Finish`: "Expected host.Logged("StoreReconciled") to contain a single item, but the collection is empty." | The wait also waits for StoreReconciled. |
| `ReconcilingHostTests.AfterAFlush_AWorkerReseedsItsRecurringJobsAndRegistration_ClearsTheFlag_AndClaimsAgain`, line 112 | The same shape as Scn500. | **Not forced.** It passed under the same sleep in the one run made. It was found by the search. | The same fix as Scn500. |

*Real-time steps that must land inside a wait of a few seconds on the server's clock.*

| Test | Cause | Reproduced by | Fix |
|---|---|---|---|
| `ResetRecoveryScenarioTests.Scn509_ASecondFlushDuringReconciliation_RestartsTheWait`, line 287 (the gate's failure) | The flag on T2 ends one LeaseDuration (3 s) after T2 by the stores' clock, which is the server's real time. The read after n1 re-seeds must come before that, and four calls lie between T2 and it. In the gate (16.6 s for the test) they took more than 3 s, and n1 rightly read Ready. This is not the `Pacing` shape: these stores are driven call by call and have no fake clock. | A delay of 3.5 s between the two reads: the gate's exact message. | A LeaseDuration of a minute, which no real-time step of the test outlasts. Both waits are passed with `Scope.PassTime(LeaseDuration)` instead of waiting for the server's clock. It passed with the 3.5 s delay in place. |
| `ReconciliationWaitTests.AWorkerThatReseededAtOnce_ClearsTheFlag_OnlyOnceOneLeaseDurationHasPassedSinceItsStart_ThenClaims` | A 3 s wait: the claim after re-seeding must run inside it. | A delay of 3.5 s before that claim: "Expected (store.ClaimJobAsync(Claim(), Ct)) to be <null> because a claim during the wait claims nothing, but found ClaimedJob …". | A minute, passed after the claim inside the wait. It passed with the delay in place. |
| `ReconciliationWaitTests.ASecondFlushDuringTheWait_IsDetectedAgain_AndTheWaitCountsFromTheLastStart` | A 2 s wait: the second flush had to be detected within half of it, after a real `Task.Delay` of the other half. | The 1 s sleep in the detecting call (`Observe`, as above): detected.Mode was "clear", not "read". | A minute, passed half at a time: before the second flush, to end the first wait, and after the re-seed. One claim is made inside the restarted wait, and the check now requires one (`NotBeEmpty`). It passed with the sleep in place. |
| `ReconciliationWaitTests.AnotherValueFlaggedDuringTheWait_IsLeftAlone_AndJoined_WhichRestartsTheWait` | A 1 s wait: the join had to read the other value before the first wait ended. | The same sleep: joined.Mode was "clear", not "read". | A minute, passed after the join. It passed with the sleep in place. |
| `MarkerAdvanceTests.AReadyWorker_AdvancesTheMarker_OnceTheIntervalHasPassedSinceTheValueItSaw_AndLeavesTheLastResetAsItIs`, line 44 (ST-075's gate, `story/st-075`, log `.claude/worktrees/st-075/artifacts/gate-final.log`; its bugs-to-fix entry is on that branch) | The same, for RecurringReconcileInterval (3 s here): the claim after the advance must come before the next advance falls due, and the first claim before the first. In the gate the test took 18 s, and the claim after the advance advanced again. | A delay of 3.5 s before that claim: the gate's exact message, "advance" where "read" was expected. | An interval of a minute, passed after the first claim. It passed with the delay in place. The class's other tests check only that an interval passed. |

**Which tests drive the stores' clock now.** Scn509, these three `ReconciliationWaitTests` tests and the `MarkerAdvanceTests` case pass their waits with `Scope.PassTime`. The clear and the advance are still decided on the store's clock (`now - start >= LeaseDuration`, `now - seen >= RecurringReconcileInterval`, at the call's time), so the wait still ends because the lease or the interval ran out, now on a clock the test moves. The exact checks stay: every clear at or after T2 + LeaseDuration, generation calls inside the wait, Reconciling on both reads before it, no claim while the marker is flagged, every clear at least one LeaseDuration after the start of the wait it ends, and the advance at or after the interval's end with a read on each side of it. Every other test in these classes still waits on the server's real clock: Scn504 through `Pacing`, Scn507, Scn508 and both Scn510s, the other four `ReconciliationWaitTests` tests, and the host tests of `ReconcilingHostTests`, `ReconcilingHealthTests`, `FlushallScenarioTests` and `ResetHealthTests`. Their checks of a wait are lower bounds (nothing claimed or cleared before it ended), which a slow machine cannot break. The one check inside a wait among them, `ReconcilingHealthTests`' "the wait of 30 seconds has not passed", already uses a lease no step outlasts.

**Replaying a GenerationProperty failure.** Each seed's run is the sequence `new Random(seed)` draws, on a namespace of its own (`p{seed}_{loss}`). To replay, set `Seeds` to the seed the message names and run that loss's row with `--filter-method "*.RandomRuns_ReportOneResetPerDetectedLoss_AndNoneWithout_AndAdvanceOnlyUnflaggedValuesOnce"`. The step and action in the message say where to look first. A burst's three concurrent claims and the server's real clock are not replayed exactly, so a failure that needs one ordering of a burst may take several runs. If it comes back, keep the whole output, and read the generation writes the recording replays at that step.

### Same causes elsewhere

- **The SQL Server clock.**
  - With no allowance under the injection, every frozen-time check that failed is now widened: Promotion (11 checks), Namespace (`TheNotificationLease…`), Notification (`AFreeLease…`, `DueDeliveries…`, `ATestRequest…`) and NotificationCooldown (`ADigest…`).
  - The checks that compare times taken within one call (`UpdatedAt` and `NextAttemptAt` against `CreatedAt`, and the like) were left exact.
  - The injection ran over the five classes (Promotion with both isolation levels, Namespace, Notification, NotificationCooldown: 137 tests) that hold frozen-time checks. The other conformance areas were not run under it. They freeze no time, and none has failed this way in a gate. A check there that bounds one call by readings in another call would need `StoreTimeWindow` too.
- **Registration staleness after the drive stops.** Every Redis test that reads `GetNodesAsync`, or runs the health check on a worker host, was checked.
  - `ReconcilingHealthTests.AReconcilingNode_…` had the same shape as Scn500. Reproduced with the same 3.5 s delay (both theory rows Unhealthy ×3), and fixed the same way.
  - `ResetHealthTests` already had the fix.
  - `ResetDetectionTests` and `ResetMemoryTests` read right after their own heartbeat, with the default 60 s lease.
  - `MemoryHealthTests` runs a client host, which counts no nodes.
- **Node clocks behind the server's.**
  - `ReconcilingHostTests` and `ReconcilingHealthTests` had private copies of the old fixed-step drive loop. They now use `Pacing` (501b9420, a review finding).
  - `StepUntilMarkerAsync` keeps its pace on purpose. The one test that holds a lease through it is the line 69 case.
  - The remaining fixed-step loops hold no short lease: a ten-step check in `ReconcilingHostTests` and in `ResetRecoveryScenarioTests`' minimal-record case, and the failover loop in `SentinelFailoverWorkTests`.

- **The first gate's two causes.**
  - Under the sleeps and delays above, 16 classes ran on the old code, one per invocation: `ResetHealthTests`, `ResetRecoveryScenarioTests`, `FlushallScenarioTests`, `ReconcilingHostTests`, `ReconcilingHealthTests`, `ResetDetectionTests`, `ResetMemoryTests`, `ResetScenarioTests`, `ResetConcurrencyTests`, `ReconciliationWaitTests`, `MemoryHealthTests`, `ConcurrentGenerationReplyTests`, `GenerationPropertyTests`, `ResetRecoveryPropertyTests`, `RunRecreationTests` and `ServerHealthTests`. The first round slept only before StoreWasReset, StoreResetRecordRestored and StoreResetAcknowledged. A second round over the first 14, with the fixes so far in place, also slept before StoreInitialised, StoreReconciliationJoined and StoreReconciled. It found Scn500, and the fixed tests passed. The failures are the forced rows above other than `MarkerAdvanceTests`, which ST-075's gate found.
  - Every log assertion in the host-driven tests was read as well, which found ReconcilingHost line 112.
  - The second shape was also searched for outside those classes, by every Redis test that lowers LeaseDuration or RecurringReconcileInterval. `ClaimPauseTests` makes its pause outlast the client's round by holding the workers' re-seeding until the client ran, so it does not need the window. `MarkerAdvanceTests`' reconciling case reads inside the default LeaseDuration of 60 s, and its other tests check only lower bounds.
  - Not matches: a detection's log lines asserted after the reconciliation ended (ReconcilingHost line 111, Scn500 lines 85–89, `ReconcilingHealthTests` line 88, Scn504 line 86, ResetHealth lines 103 and 265, Scn510 line 400). The line is logged at the start of a wait that lasts at least a LeaseDuration, so its thread would have to stall for longer than that. The tests that drive `ResetNode` stores call by call (`ResetConcurrencyTests`, `ResetRecoveryPropertyTests`, Scn507 to Scn510) read logs that their own call wrote before it returned.

### What production sees

`Pacing`, `StepUntilMarkerAsync` and the health tests' StaleNodeAge are test support. In production a host's clock and the Redis server's run in the same real time, so a node renews every LeaseDuration / 3 of real time and heartbeats as often. Neither the lapse nor the staleness can come from the clocks drifting apart. A lease lapses, or a registration ages out, only when a node really stops renewing or sending heartbeats for LeaseDuration (a pause, a lost connection). Recreate-run then refusing to bring the run back is the specified behaviour (REQ-522). `ClockStepBack` changes only the conformance suite, which store authors run in their tests. No host reads it.

### Decisions and trade-offs

- **Both edges move, and that is right.** A step back between the first reading and the call puts the call's time below the first reading. A step back between the call and the second reading puts it above the second. Widening only the lower bound would leave the second case failing. The coordinator confirmed this; it is in `StoreTimeWindow`'s comment and in `docs/store-conformance.md`. Don't "fix" it back to the lower bound alone.
- **An allowance, not a promise.** The doc comment and the docs say `ClockStepBack` is for a test clock that cannot be frozen. It does not say the store's times are ordered within that much. Bounds within one call stay exact. A store that declares zero is checked exactly as before, which the in-memory, PostgreSQL, SQLite and Redis runs of every changed class show.
- **One constant, a second.**
  - The coordinator asked for one number for the allowance and for the adapter's existing pass pad.
  - A second is about 50 times the largest step back measured. It sets how precisely SQL Server's promotion checks judge a reported next-due time: within a second either way, against 10 s or more between the checks' jobs.
  - The review pointed out that a store measuring its next-due time from a clock up to a second off would pass on SQL Server. That trade-off is accepted and written next to the constant.
  - The mutation tests show that at 50 ms the widened checks still fail a store 200 ms off, and one that counts other namespaces' jobs.
- **The free-lease check passes `shortLease + ClockStepBack`.** Without it, a store that stamps the take from a1's expiry would fail on SQL Server only because of the adapter's pad, by one tick (review finding, b3462f80).
- **StaleNodeAge for the health tests, the registry read for ReconcilingHost line 105.**
  - The health check reads through `GetNodesAsync`, so a health test cannot read around the filter. It uses the existing `ResetHealthTests` pattern.
  - Line 105 asserts that the worker wrote its registration again, which the registry itself shows. Raising StaleNodeAge there would also have worked.
  - The review accepted the two shapes. They are not two ways of doing one thing: one keeps a node counted, the other checks a write.
- **`Pacing` steps by the real time since the last step.** It is not a longer timeout or a retry: it keeps the test's model, hosts at least as fast as the server, true on a slow machine. While steps are quick, nothing changes.
- **`Scope.PassTime` for the waits a test must call inside, not a longer real wait.** A lease of a minute alone would make those tests wait two minutes. With `PassTime` they finish faster than before, and the window can only end when the test moves the clock. `ResetRecoveryPropertyTests` and `ResetConcurrencyTests` already pass the reconciliation's wait this way. The other tests keep the server's real clock, so the classes still cover a wait that ends in real time.
- **Wait for the log line, not for both.** A log line follows its state change, so a wait for the line covers both. The tests still assert the state after it.
- **Deviations.**
  - The first two injection runs filtered the five affected SQL Server classes in one invocation (one container, but not one class per run). Every run after that was one class per invocation.
  - Two SQL Server container start crashes happened, recorded in `stories/bugs-to-fix.md` (804a4968). Each was retried once and passed.
  - A crash before the class runs is not a run of the class, so the retries count toward ten in a row, as the coordinator decided.
  - I first reported the 09:41 crash's stack as empty. It was not; the frames are in the bugs-to-fix entry.
  - The three later failures were taken up after the story was closed. `MarkerAdvanceTests`' entry in bugs-to-fix is on ST-075's branch, not this one; the coordinator removes it when merging. The injections were first written by the story's earlier agent, which was stopped part way. Its partial `ResetHealthTests` change was reviewed and kept as it was.

### Verified

- **SQL Server, Release, one class and one container per invocation, each container removed after its run:**
  - `JobLogConformanceTests`: 10 of 10. Run 10 hit a container start crash, and its retry passed.
  - `PromotionConformanceReadCommittedSnapshotTests`: 10 of 10. Run 6 hit a start crash, and its retry passed.
  - Once each: `PromotionConformanceTests` (13), `NamespaceConformanceTests` (66), `NotificationConformanceTests` (20) and `NotificationCooldownConformanceTests` (25).
  - The RedisNotifications SQL Server classes once each: Promotion 13, Namespace 66, Notification 20, NotificationCooldown 25, JobLog 8.
  - After the review's free-lease and StepBackPass changes, Notification and NotificationCooldown once each: Notification 20/20, NotificationCooldown 25/25.
  - Log: `artifacts/st101-runs-sqlserver.log` in this branch's worktree.
- **Other stores, so nothing else got looser:**
  - In-memory: 169 of 169, `ConformanceMutationTests` included.
  - PostgreSQL: 143 of 143.
  - SQLite: 132 of 132.
  - Redis: 132 of 132.
  - RedisNotifications PostgreSQL: 132 of 132.
  - The mutation tests at a 50 ms `ClockStepBack`: 20 of 20, with `ConformanceCoverageTests`.
  - Log: `artifacts/st101-other-stores.log`.
- **Redis, each changed class 10 runs in a row** (`ReconcilingHostTests`, `FlushallScenarioTests`, `ResetRecoveryScenarioTests`, `GenerationPropertyTests`, `ReconcilingHealthTests`, `ResetHealthTests`, run together): 10 of 10 runs, 29 tests each, at 501b9420. Log: `artifacts/st101-runs-redis.log`.
- **GenerationPropertyTests:** 30 of 30 runs of the theory before the review fixes (`artifacts/st101-genprop-flush-loop.log`).
- **Forced reproductions after their fixes:** each passed, as in the table.
- **Bellhop.Packaging.Tests:** 185 of 185, packed as the gate packs (BELLHOP_PACKAGES_DIR set). Run without it, the fixtures packed src/ twice at once and 15 tests failed on a locked nuspec; that is outside this story and is recorded in bugs-to-fix.
- **Every commit builds** (`git rebase main --exec` with a Release build): 15 of 15 commits, 0 warnings and 0 errors each (`artifacts/st101-rebase-exec.log`).
- **Reviews:**
  - The dotnet-code-reviewer read main...HEAD. Its findings 1, 3, 5, 6 and 8 have their own commits. Finding 2 is answered in the constant's comment. Findings 4 and 7 are recorded here.
  - /security-review: no findings.
- **The later causes, Redis, Release, one class per invocation:**
  - Under the sleeps and delays, the old code failed as the tables say, and the fixed code passed (`artifacts/st101b-inject-*.log`, `st101b-inject2-*`, `st101b-fixed-inject-*`, `st101b-fixed-inject2-*`, `st101b-inject-old-MarkerAdvanceTests.log` and `st101b-inject-fixed-MarkerAdvanceTests.log`).
  - With every injection removed, 10 runs in a row of each fixed class: `ResetHealthTests` (7 tests), `ReconcilingHostTests` (7), `FlushallScenarioTests` (1), `ResetRecoveryScenarioTests` (7) and `ReconciliationWaitTests` (7), 50 of 50 runs passed (`artifacts/st101b-runs-redis.log`); `MarkerAdvanceTests` (7), 10 of 10 (`artifacts/st101b-runs-markeradvance.log`).
- **Every commit builds, again:** main has not moved from 34a2a1dc. `git rebase main --exec` with a Release build built the 19 commits up to 39210d00 with no warnings or errors (`artifacts/st101b-rebase-exec.log`). The MarkerAdvance commit, made after, was built at its tip (`artifacts/st101b-build-6403f902.log`).
- **Full gate:** the first gate, at 0b72c51b, failed 2 of 13,671 tests (`artifacts/gate-final.log`); both are fixed above. The gate on the fixes, rebased onto main ca5e18a5 (tip 539a86d9, `artifacts/gate-final.log`; the first is `gate-final-1.log`), ran 14,102 tests: 14,041 passed, 59 skipped, 2 failed. Neither is in this story's area or in a file it changed, and both classes passed when run again on their own (ClaimAndRunTests 28 of 28, DeadlockRetryStoreTests 5 of 5): `ClaimAndRunTests.SuccessWriteThatKeepsFailing_…(leaseDuration: "00:00:01")` and `DeadlockRetryStoreTests.ACallMadeADeadlocksVictimOnEveryRun_…(call: "batch")`, a deadlock in the test database's cleanup. Both are recorded in bugs-to-fix. By the coordinator's decision no third gate ran: every test this story changed passed in it.

### Where to look hardest

- **GenerationProperty flush case: the one case without a proven root cause.** If it fails again, the message now names the seed, step and action. Replay it as described above before changing anything.
- **`ConformanceStore.ClockStepBack`** is new public API in a published package, additive with a zero default. Its precision on SQL Server is a second, as the constant's comment says.
- **Two of the step-back passes are in checks that are not frozen.** These are `DueDeliveries…` and `ATestRequest…` (review finding 4, predating the branch). A store that could freeze but is not asked to there, such as PostgreSQL's, still reads "due at once" across two calls on its live clock. It has not failed. If it ever does, freezing in those wrappers is the change.
- **The five tests that now pass their waits with `Scope.PassTime`.** The offset is shared by every store of the test and only moves forward, so each minute passed also ages every lease and record the test holds by a minute. Scn509's j1 renews a lease of five minutes, and at most a minute passes after each of its renewals. A change that shortens that lease, or passes more time, would let it lapse, and the test would then fail on recreate-run's refusal, not on the wait.
- **ReconcilingHost's AfterAFlush, line 112, was fixed for its shape alone.** It passed under the sleep that failed Scn500. If it fails again on StoreReconciled, the wait above it is where to look.
- **`Pacing.HostsUntilAsync`** is shared by five Redis test classes. A test that needs the hosts' clocks to move in small steps whatever real time does should not use it.
