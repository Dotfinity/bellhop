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

Status: in progress
