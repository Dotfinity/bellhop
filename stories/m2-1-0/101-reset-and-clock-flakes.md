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

Status: not started
