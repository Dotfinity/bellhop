# Bugs to fix

Known bugs and flaky tests that were seen and deliberately left for later. Each entry says where it was seen and what is known. When one is taken up, it becomes a story (`NNN-short-slug.md`) and its entry here is removed.

## Flaky tests

### PostgreSQL: `ThrottleRaceTests.AMaxLoweredAndRaisedWhileTwoNodesClaim_JudgesEveryLaterClaimByTheNewMax_AndStopsNoRunningJob`

- **Seen:** ST-058's gate 1, on 2026-12-02. The log is `.claude/worktrees/st-058/artifacts/gate-final.log`.
- **Failure:** "claims were made under several Maxes, three holding the key at once under a raised one, but found False" (`ThrottleRaceTests.cs:205`), after a 2-minute run.
- **Known:**
  - Not reproduced, and not investigated.
  - ST-094 fixed two sibling throttle tests whose "reached its Max" check held only when runs overlapped by chance. Those runs now hold their slots until the audit has seen the key at Max. This case, where the Max is lowered and then raised, was not covered by that fix and may need the same treatment.
- **Decided:** fixing it was deferred on 2026-12-02. Until it is fixed, a gate that fails only on this test is reported, not re-run.

### PostgreSQL tests: client port exhaustion on Windows

- **Seen:** ST-056's gate 2, on 2026-12-02 (`NotificationLeaseStoreTests.NodesWritingAtRandomMoments_LandOnlyTheWritesOfTheTakeThatHoldsTheLease`), and earlier gates. The log is `.claude/worktrees/st-056/artifacts/gate-final-2.log`.
- **Failure:** `NpgsqlException: Failed to connect to 127.0.0.1:<port>`, `SocketException: Only one usage of each socket address is normally permitted` (WSAEADDRINUSE). Windows ran out of client ports for new TCP connections, most likely from connections left in TIME_WAIT across the suite's many test databases and pools.
- **Seen again:** ST-073's gate 1, on 2026-12-03 (`story/st-073`, tip 98e9881a), as `RedisNotifications.Tests` `Conformance.PostgreSqlClaimConformanceTests.ManyCallersClaimingOneJob_ByIdOrFromItsQueue_GiveItToExactlyOne`, "Failed to connect to 127.0.0.1:63645 ... Only one usage of each socket address". The log is `.claude/worktrees/st-073/artifacts/gate-final-1.log`.
- **Known:** it is an environment limit of this machine under a full gate, not a product bug, and the failing test changes from run to run.
- **Decided:** fixing it was deferred. Until it is fixed, a gate that fails only on this is reported, not re-run.

## To watch

### SQL Server: `JobLogConformanceTests.SetJobProgress_StoresTheFractionMessageAttemptAndTheStoresTime_EachReportReplacingTheLast_AndRefusesInvalidValues`

- **Seen:** once, in ST-100's gate on 2026-12-03 (`story/st-100`, tip 9f321fc7). The log is `.claude/worktrees/st-100/artifacts/gate-final.log`.
- **Failure:** "Expected second.ReportedAt to be after <2026-12-03 18:14:20.6419476 +0h> because each report is stored with the store's time when it is made, but it was <2026-12-03 18:14:20.6419476 +0h>."
- **Known:**
  - ST-100 does not touch job progress or this check; its only SQL Server store change is the promotion batch.
  - Not rerun: the coordinator ruled out another SQL Server run for it.
  - Likely cause, unverified: SQL Server keeps a real clock (`PassTimeAsync` does not move it), and two progress reports in a row can read the same `SYSUTCDATETIME()`, whose resolution is coarser than the gap between the calls. The check requires strictly later times, so it may be the check's assumption rather than the store.
- **Same suspected cause, another check:** ST-067's gate on 2026-12-04 (`story/st-067`, tip 1703e4dc; log `.claude/worktrees/st-067/artifacts/gate-final.log`) failed `PromotionConformanceReadCommittedSnapshotTests.RacingPromotions_MoveEachDueJobOnce_AndEachReportsTheJobStillAhead` with a time 7 µs short. Two conformance checks now point at SQL Server's real clock against checks that expect exact or strictly later times.
- **Next step:** investigate the check's ordering rule against `TimeResolution`.

### Test support: `JobNode` declares an hourly recurring job by default

- **Seen:** on 2026-12-03, as the cause of `TransactionalEnqueueNodeTests` finding one job more than committed in ST-073's gate 1. The same flake was then shown, by injection, in `BulkEnqueueTests`, `RecurringWriteStoreTests` and `ThrottleNodeTests`. All four are fixed.
- **Known:** `JobNode.StartAsync` registers `AttributedJob` unless told `attributedJob: false`, and with it the recurring jobs "hourly" (`0 * * * *`) and "nightly" (`0 3 * * *`) in `attribute-queue`. When the store's clock passes the top of the hour while a test's worker nodes run, a trigger pass stores one occurrence job there, which no default worker claims. A test that counts every row of `bellhop.jobs`, groups every row by its payload, or waits for every row to end then fails, but only in a test that spans the hour. To prove one, set the hourly job's `next_run_at` to `date_trunc('hour', statement_timestamp())` and run `JobNode.RunTriggersAsync` on the workers.
- **Idea, not done:** make `attributedJob` default to false, so only the tests that need `AttributedJob` or its recurring jobs ask for it. That touches every test that relies on it today, so it was left for a story of its own.
- **If it comes back:** a test with worker nodes that fails with one extra row, a null payload field, or a wait for every job to end, is this. Start its nodes with `attributedJob: false`, or, in a recurring test, count the declared jobs' occurrences too.

### Redis: `NotificationWaitTests.AWait_EndsOnTheWakeupAnotherNodesWritePublished_RoundAfterRound`

- **Seen:** once, in ST-062's gate on 2026-12-03 (`story/st-062`, tip a76d02f3). The log is `.claude/worktrees/st-062/artifacts/gate-final.log`.
- **Failure:** "Expected wait.IsCompleted to be False because nothing was written in round 0 yet, and the in-memory store pushes nothing, but found True" (`NotificationWaitTests.cs:36`). A wait of UseRedisNotifications over an in-memory store ended before any write.
- **Known:**
  - ST-062 changes neither `RedisWakeups` nor `RedisNotifyingJobStore`; it only makes the channels key-routed, which StackExchange.Redis documents as no change off a Cluster.
  - The class passed 3 of 3 alone right after the gate, and in every other whole-project run of Bellhop.Redis.Tests on ST-062's branch.
  - An unconfirmed guess: under the gate's load, StackExchange.Redis drops and restores the subscription connection; `RedisWakeups.OnConnectionRestored` then calls `Wake()`, which by design ends the next wait.
- **If it comes back:** log the client's ConnectionFailed and ConnectionRestored events in the test; if a restore precedes the early end, the test must allow a wake-up after a restore rather than assert none.

### Redis: `NotificationShutdownTests.DisposingDuringAnOutage_OnTheApplicationsMultiplexer_DoesNotWaitForRedis`, a port taken while the container was stopped

- **Seen:** once, in a whole Bellhop.Redis.Tests run on Valkey 9.0 on ST-062's branch, on 2026-12-03 (`artifacts/st062-tier1-run1.log`).
- **Failure:** "docker start exited with 1: ... ports are not available: exposing port TCP 127.0.0.1:52258 ... bind: Only one usage of each socket address" (`RedisServer.StartStoppedContainerAsync`, from `NotificationShutdownTests.cs:53`).
- **Known:** a dedicated container keeps its port across a stop so its clients reconnect to the same address; while it was stopped, another connection of the run took the port. It is the test support's port choice, not the product. Not seen again in the later runs.
- **If it comes back:** have the dedicated server reserve its port, or retry the start with a wait, as the topology fixture retries a taken port.

### Redis: `MemoryFootprintTests.ANodesHeap_DoesNotGrowWithTheJobsStored_OnlyWithTheJobsInFlight` in Debug runs

- **Seen:** on 2026-12-03, on ST-062's branch, in Debug runs of the class alone: 2 of 4 failed with ST-062's change to the seed script, and 1 of 3 without it.
- **Failure:** the node's heap above its baseline by more than the 768 KB tolerance: once 4.7 MB with the history stored, once about 2.8 MB for both history and backlog after a low baseline.
- **Known:** it passed in every Release whole-project run and in the gate. The sampling seems sensitive to what the node and the runtime keep during the measured window in Debug.
- **If it comes back:** record the baseline and each sample with the GC's own counts, and check whether a forced full collection before each sample steadies them.

### Redis: `GenerationPropertyTests.RandomRuns_ReportOneResetPerDetectedLoss_AndNoneWithout_AndAdvanceOnlyUnflaggedValuesOnce(loss: "flush")`, one unexplained failure

- **Seen:** once, on 2026-12-02, in a filtered run during ST-060's review fixes (`story/st-060`), just after the commit that stamps each generation call (28209338). Its output was not kept, so the message and the failing seed are not known.
- **Known:**
  - Three later runs of the class passed 3 of 3, and so did two whole Bellhop.Redis.Tests runs and ST-060's gate.
  - A reading of the reset, join and clear paths found no way for a flush run alone to give zero resets or two.
  - The runs make no overlapping calls on one store, so the rule for crossed replies does not come into play.
  - An unconfirmed guess: under load, a late connection event from StackExchange.Redis, or the 30-second timeout in the run's reconnection step.
- **If it comes back:** first make every failure name its seed. Today only the per-seed reset count names it; a timeout thrown inside a run, and the coverage checks after the loop, do not. Wrap each seed's run so that any failure carries `seed <n>`, then replay that seed.

### Redis: `NotificationConformanceTests.DueDeliveries_ArePendingOnesDueByTheStoresClock_EarliestDueFirstThenById_UpToTheCount`

- **Seen:** once, on 2026-12-03, in a whole Bellhop.Redis.Tests run on ST-061's branch (`story/st-061`, tip 440cab5f's parent). The log is `.claude/worktrees/st-061/artifacts/st061-redis-tests-full.log`.
- **Failure:** "Expected (DueIdsAsync(store, 10)) to be equal to {3L, 4L} because only pending deliveries that are due are read; sent, failed and suppressed ones never, but found empty collection." This is the check's first read of due deliveries (`NotificationStoreChecks.cs`).
- **Known:**
  - ST-061 changes nothing under notifications.
  - The class passed 20/20 in a filtered run right after, and the check passed in ST-061's gate and in a second whole run.
  - An empty first read suggests the deliveries' due time was after the store's clock at the read, under the whole project's load.
- **If it comes back:** compare the due time the create wrote with the TIME the read used; check whether the conformance store's time offset is applied to both.

### Redis: `ReconcilingHostTests.AfterAFlush_AWorkerReseedsItsRecurringJobsAndRegistration_ClearsTheFlag_AndClaimsAgain`

- **Seen:** once, in ST-074's gate on 2026-12-03 (`story/st-074`, tip 9fa7f0c3 on main c92e0220). The log is `.claude/worktrees/st-074/artifacts/gate-final.log`.
- **Failure:** "Expected (store.GetNodesAsync(Ct)) to contain a single item, but the collection is empty" (`ReconcilingHostTests.cs:105`). After the flush, the worker's registration was not back yet when the test read the nodes.
- **Known:** ST-074 changes no product code and no existing test project. Not investigated.
- **If it comes back:** check whether the test waits for the re-registration itself, or only for the flag to clear, which may come first.

### Redis: `ReconcilingHostTests.AWorkerWithEverySlotBusy_WritesAMissingMarker_AtItsNextLeaseRenewal`, end-runs before renew-lease

- **Seen:** once, in ST-074's gate on 2026-12-03 (`story/st-074`, tip 9fa7f0c3 on main c92e0220). The log is `.claude/worktrees/st-074/artifacts/gate-final.log`.
- **Failure:** "Expected Writer(lines)[0] to be the same string because with no slot free the lease renewal is the read that finds the marker missing, but they differ at index 0": the first write of the marker was by `end-runs`, not `renew-lease` (`ReconcilingHostTests.cs:69`).
- **Seen again:** ST-068's gate on 2026-12-03 (`story/st-068`, tip 18c3ddc7 on main e0917012), with the same message: "Expected Writer(lines)[0] to be the same string because with no slot free the lease renewal is the read that finds the marker missing", actual `end-runs`, expected `renew-lease`. The log is `.claude/worktrees/st-068/artifacts/gate-final.log`. ST-068 changes no reconciliation, run-ending or lease code.
- **Known:** an earlier cause of this test's failure was fixed in ST-060 (62c0bc02: the marker is removed inside the recording; see ST-060's notes). This is a different ordering: a run ended, and its `end-runs` call found the marker missing, before the next lease renewal did. ST-074 changes no product code and no existing test project. Not investigated.
- **If it comes back:** check whether a held run can end (its handler's hold released, or a timeout) before the renewal the test waits for, under a loaded machine.

### PostgreSQL: `DashboardJobsTests.AShutdownRelease_IsReleasedAtShutdown_AndTheNextAttemptReusesItsNumber_AndARequeueStartsAgain`

- **Seen:** ST-060's gate 1, on 2026-12-02. The log is `.claude/worktrees/st-060/artifacts/gate-final.log`.
- **Failure:** "Expected (store.PromoteDueJobsAsync(10, "promoter", Ct)) {empty} to contain Bellhop.Jobs.JobId { Value = "0000000000000000001" }" (`tests/Bellhop.Dashboard.Tests/JobsApiChecks.cs:476`, through `PostgresJobsApi.RunAsync`).
- **Known:** seen once, and not investigated. ST-060 changes nothing under PostgreSQL or the dashboard. An empty promotion suggests the check ran before the released job's due time by the database's clock.
- **If it comes back:** check whether the test waits for the job's due time by the store's clock before it promotes.

### SQL Server 2025 test container crashes while starting

- **Seen:** five times.
  - ST-055's gate 1, on 2026-12-02: every SQL Server test failed.
  - ST-063's gate 1, on 2026-12-02: 830 tests of Bellhop.RedisNotifications.Tests failed. The log is `.claude/worktrees/st-063/artifacts/gate-final.log`.
  - A targeted run of the ST-055 follow-up, on 2026-12-02.
  - ST-066's gate, on 2026-12-03: Bellhop.RedisNotifications.Tests again, while Bellhop.SqlServer.Tests started its own container. The log is `.claude/worktrees/st-066/artifacts/gate-final.log`.
  - ST-068's filtered run of `PostgreSqlLaunchConformanceTests` (Bellhop.RedisNotifications.Tests), on 2026-12-03, about 16:00. As far as is known, it was the only SQL Server run going, which would make this a single container start, not two at once. Its crash report gave "Reason: 0x00000002", but the stack frames were not kept. An immediate rerun passed.
- **Failure:** "The SQL Server container for the tests stopped while it was starting … exited 1 false". The child sqlservr (process 11) core-dumps, and the image's crash handler runs. It is not killed for memory: OOMKilled is false, and Docker's VM has 24 CPUs and 63 GB.
- **Known:**
  - Why sqlservr died was in none of the four messages. It writes its crash report (reason, signal, stack) to stderr, which the fixture did not read. On stdout, the crash handler's hundreds of lines filled the 30-line tail. The error log could not be read either ("Unable to read beyond the end of the stream").
  - Since 314df301, the message has the server's last lines before the crash handler ran, sqlservr's crash report up to its timestamp, and the error log's last 60 lines, copied to a file. This was proved with an injected SIGSEGV and with a weak SA password. The handler's `paldumper-debug.log` says only how the dump was written, so it is not included.
  - Two containers starting at once did not reproduce it on an idle machine: 10 rounds of two simultaneous starts, with the fixture's settings, all reached "SQL Server is now ready for client connections". The script stopped watching each container at that line, so a crash later in the server's setup (msdb's upgrade goes on after it) would not have been seen. Single starts were not run, as the pairs gave nothing to compare.
  - A crash writes a dump of about 2.3 GB into the container before it exits.
  - A rerun passes. The fixture does not replace a crashed container, on purpose.
- **If it comes back:** read the crash report in the failure message (its Reason and Stack) before deciding on a fix. If the cause stays unknown, the cheapest guard against starts at once is a cross-process lock that serialises the suite's SQL Server starts until each accepts logins. It is not proven to help.

### Core: `Notifications.ChannelHttpClientTests.AWebhookChannel_SendsThroughTheRegistrationItNames_AndEveryHandlerOfIt_WhichAloneAddsCredentials(type: Teams)`

- **Seen:** ST-059's gate 1, on 2026-12-02. The log is `.claude/worktrees/st-059/artifacts/gate-final.log`.
- **Failure:** "Expected (delivery.State, delivery.Attempts) to be (Sent, 1), but found (Pending, 1)" (`ChannelHttpClientTests.cs:39`).
- **Known:** seen once, and not investigated. The pattern (the attempt counted, the state not yet Sent) suggests the test reads the delivery between the attempt's write and the state's write. That is the "write after the asserted event" shape ST-094 fixed elsewhere.
- **If it comes back:** prove the cause with a delay injected between the two writes, then make the test wait on the state it asserts.

### Core: `Notifications.ChannelOutboundRulesTests.WithTheDefaultEmptyAllowlist_NothingIsSent_AndTheDeliveryIsFailedAtOnce_CountedLoggedAndMeasured(type: Webhook)`, a sibling of the entry above

- **Seen:** once, in ST-074's gate on 2026-12-03 (`story/st-074`, tip 9fa7f0c3 on main c92e0220). The log is `.claude/worktrees/st-074/artifacts/gate-final.log`.
- **Failure:** "System.TimeoutException : Timed out waiting until the sender claimed an attempt at delivery 1" (`ChannelHarness.cs:152`, from `ChannelOutboundRulesTests.cs:43`), after 30 s.
- **Known:** the same channel test support as `ChannelHttpClientTests` above, and another delivery whose attempt was not where the test looked in time. ST-074 changes no product code and no existing test project. Not investigated.
- **If it comes back:** check whether the sender ran at all in the 30 s (its loop, its clock) before treating it as the read-between-writes shape above.

### SQL Server: `LoneStatementDeadlockTests`, one unexplained failure

- **Seen:** during the ST-055 follow-up (`fix/st-055-deadlocks`), on 2026-12-02. The test failed once in 40 runs while it was first being looped, and its output was not kept.
- **Known:** 70 later runs, and 20 more on the final build, all passed.
- **If it comes back:** keep the output, and check whether the forced deadlock formed before the call it targets.

### Core: `Telemetry.MetricsTests.MeterListenerThatThrowsAtEveryMeasurement_IsLoggedOnce_AndJobsRunAsWithoutIt`

- **Seen:** once, in ST-071's gate on 2026-12-03 (`story/st-071`, tip 5c26577a on main f32320ae). The log is `.claude/worktrees/st-071/artifacts/gate-final.log`.
- **Failure:** "Expected node.Logged("TelemetryListenerFailed")[0] "A listener of Bellhop's activity source or meter threw while Bellhop recorded bellhop.jobs.started; ..." to contain "bellhop.jobs.enqueued"" (`MetricsTests.cs:352`).
- **Known:** ST-071 changes no telemetry, and its node sampler records no measurement. The test passed 5/5 run alone right after. An unverified guess: the test's process-wide MeterListener saw a measurement from another test running in parallel, so the first failure it logged was not its own node's enqueue. That is the same shape as ST-096's listener interference.
- **If it comes back:** check whether the listener's callback receives measurements of another node's meter (the instrument's scope), and filter by the node's scope at the callback as well as at publication.

### SQL Server: `RequestRecordingTests.ARequestStillRunningWhenTheRecordingIsRead_IsRecorded`

- **Seen:** once, in ST-071's gate on 2026-12-03 (`story/st-071`, tip 5c26577a on main f32320ae). The log is `.claude/worktrees/st-071/artifacts/gate-final.log`.
- **Failure:** "Expected requests to contain a single item, but the collection is empty." (`RequestRecordingTests.cs:36`).
- **Known:** the test belongs to the ST-055 follow-up c75c0600 ("read the SQL Server request recording only once the recorded requests have ended"), and failed on its own subject: a request still running when the recording was read was not recorded. ST-071 does not touch the SQL Server test support. Not investigated.
- **If it comes back:** check whether the request had reached the server, and the recording's session started, before the read; the recording may not yet see a request that is still being sent.

### Core: `Jobs.BatchTests.ABatchCreatedByAHandler_HasTheRunningJobAsEachMembersParent_NoParentForItsContinuations_AndCarriesItsTraceContext`

- **Seen:** once, in ST-072's gate on 2026-12-03 (`story/st-072`, tip 0aa28922 on main b2a543e1). The log is `.claude/worktrees/st-072/artifacts/gate-final.log`.
- **Failure:** "System.ArgumentOutOfRangeException : Index was out of range. Must be non-negative and less than the size of the collection. (Parameter 'index')" (`BatchTests.cs:153`): the test's log of the jobs the handler created held fewer than the three it reads.
- **Known:** ST-072 does not touch batches. The class passed 27/27 three times in a row right after. An unverified guess: `RunUntilAsync` returns once the members `r-1` and `r-2` have run, which can be before the handler's creations are all written to the test's `CreatedLog`, so the test reads that log too early.
- **If it comes back:** check when `CreatedLog` records each creation against when the members run, and wait for the three creations before reading them.

### Redis: `FlushallScenarioTests.Scn500_FlushallIsDetected_AndRecurringJobsComeBack`

- **Seen:** once, in ST-072's gate on 2026-12-03 (`story/st-072`, tip 0aa28922 on main b2a543e1). The log is `.claude/worktrees/st-072/artifacts/gate-final.log`.
- **Failure:** "Expected acknowledged.Select(r => r.Status) to be equal to {HealthStatus.Degraded, HealthStatus.Degraded, HealthStatus.Healthy} because the node recovers through HealthyAfterPasses passing runs, but {HealthStatus.Unhealthy, HealthStatus.Unhealthy, HealthStatus.Unhealthy} differs at index 0" (`FlushallScenarioTests.cs:100`). The health stayed Unhealthy after the reset was acknowledged.
- **Known:** reset health belongs to ST-061. ST-072 changes no Redis health, reset or reconciliation code; its only Redis change is the read-only `GetLatestOccurrencesAsync`. Not re-run (it needs a container) and not investigated.
- **If it comes back:** log each health check's result and its reason across the acknowledgement, and check what kept the node Unhealthy rather than Degraded: the store's state, a failed check, or the run order of the health passes.

### Acceptance: `DashboardBrowser.cs` expects an outdated dashboard

- **Seen:** on 2026-12-04, while ST-070 added the tags and throttles pages; not as a failing run.
- **Known:**
  - `tests/Bellhop.Acceptance.Tests/TestSupport/DashboardBrowser.cs` expects 6 navigation links. Main already had 8 before ST-070 (Overview, Jobs, Recurring, Dead letters, Queues, Nodes, Notifications, Launch, and API keys where keys are accepted); ST-070 makes it 10.
  - Its `Ready` selector also lacks the markers of the nodes, launch, tags and throttles pages, so changing the count alone would not fix it.
  - It runs only with `BELLHOP_ACCEPTANCE=1`, and CI sets that only for the traits NFR-57, TECH-105 and NFR-18, which DashboardRunTests does not carry; so neither the gate nor CI runs it. It was not run here.
- **Next step:** take the links and the Ready markers from `tests/Bellhop.Dashboard.Tests/Browser/DashboardPages.cs`, which the dashboard's own browser tests keep up to date, and run the acceptance dashboard tests once with Docker.


### Dashboard browser: `ThrottlesPageBrowserTests.TheList_IsReadAgainAsTheOverviewChanges_AtMostOnceEveryFifteenSeconds`

- **Seen:** once, in ST-067's gate on 2026-12-04 (`story/st-067`, tip 1703e4dc). The log is `.claude/worktrees/st-067/artifacts/gate-final.log`.
- **Failure:** Playwright: "Cannot fast-forward to the past".
- **Known:** ST-070's test; ST-067 does not touch the throttles page. It passed 3/3 when its class ran alone. Not investigated.
- **If it comes back:** check whether the test moves the browser clock to an instant the page's own clock has already passed under load.

### Redis: `ResetRecoveryScenarioTests.Scn504_ARunKeepsItsConcurrencyKeyHoldAcrossAFlush`

- **Seen:** once, in ST-067's gate on 2026-12-04 (`story/st-067`, tip 1703e4dc). The log is `.claude/worktrees/st-067/artifacts/gate-final.log`.
- **Known:** ST-061's scenario; ST-067 does not touch Redis. Not investigated. It is the fifth Redis reset or reconciliation test on this list (with `GenerationPropertyTests`, both `ReconcilingHostTests` entries and `FlushallScenarioTests.Scn500`), so those real-time reset tests are worth one look together.