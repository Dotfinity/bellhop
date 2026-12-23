# Bugs to fix

Known bugs and flaky tests that were seen and deliberately left for later. Each entry says where it was seen and what is known. When one is taken up, it becomes a story (`NNN-short-slug.md`) and its entry here is removed.

## Flaky tests

### Core: `BlockedJobTests.AJobWaitingOnItsKey_StaysEnqueuedUntouchedAsTheClocksRunOn_WhileLowerPriorityJobsRun_AndRunsAtAttemptOneOnceTheHolderEnds`

- **Seen:** ST-129's gate, on 2026-12-19, on net11.0 only (net10.0 passed). The log is `artifacts/st129-gate.log`.
- **Failure:** `TimeoutException: Timed out waiting until an hour passed` from `Eventually.Async`, after 30 seconds, under the full gate's load.
- **Known:** the class passed 4/4 on both frameworks when rerun alone straight after. Not investigated; ST-129 changed no code or test this exercises.
- **Decided:** not yet; recorded for the owner.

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
- **Seen again:** the dependency update's gate, on 2026-12-19, as `RedisNotifications.Tests` `PostgreSqlNotificationTests.TwoNodesUnderInjectedSignals_NeverReadOrWriteAKey_AndEveryJobIsWhatTheDatabaseHolds` (net10.0), "Failed to connect to 127.0.0.1:58757". The machine has Windows' default dynamic port range, 49152 to 65535 (16,384 ports).
- **Seen again:** the dependency update's gate 2, on 2026-12-19: Redis `SentinelFailoverTests.SentinelFailover_TheStoreChecksTheNewPrimaryBeforeItsNextCall_AndReportsThatServersSettings` (net10.0), whose `ReplicatedRedisServer` fixture's `docker run` could not bind host port 127.0.0.1:63604, "address already in use". The log is `artifacts/deps-update-gate-2.log`.
- **Known:** it is an environment limit of this machine under a full gate, not a product bug, and the failing test changes from run to run.
- **Decided:** fixing it was deferred. Until it is fixed, a gate that fails only on this is reported, not re-run.

## To watch

### Tests that failed in ST-076's gates and passed alone

- **Seen:** ST-076's gate 1, on 2026-12-04 (`story/st-076`, tip 0c429944 on main 0a74904c). The log is `.claude/worktrees/st-076/artifacts/gate-final.log`. ST-076 changes only tests, build files and docs, and none of these classes or what they test.
- **Failures:**
  - Redis `ReplicationTests.PrimaryWithAReplica_NotesAsynchronousReplicationAfterEachConnection_ButNotOnLeavingReconciling`: "Expected store.Readiness.EnterReconciling()[0] to be True, but found False" (`ReplicationTests.cs:32`).
- **Known:** each class passed on its own straight after, at tip 2675105f: ReplicationTests 7/7, ThrottleRaceTests 7/7. Not investigated. The Redis one ran under the full gate's load; the PostgreSQL one looks like a timing window where no retry had come due yet.
- **Seen again:** ST-076's gate 2, on 2026-12-04 (tip 283aae7e; `.claude/worktrees/st-076/artifacts/gate-final-2.log`): Docs `HealthEndpointsTests.WithTheStoreReachable_ReadinessPasses_AndReportsHealthyFromItsThirdPassingRun` ("Expected probes to be equal to ..."), which ST-049 also saw under load. It passed alone straight after, 2/2.
- **Seen again:** ST-102's gate, on 2026-12-04 (`story/st-102`, tip 2108c44c on main 9cf03c12; `.claude/worktrees/st-102/artifacts/gate-final.log`). Docs `HealthEndpointsTests.WithTheStoreReachable_ReadinessPasses_AndReportsHealthyFromItsThirdPassingRun` failed at `HealthEndpointsTests.cs:57`: the probes were {503 Unhealthy, 503 Unhealthy, 200 Degraded}, not {200 Degraded, 200 Degraded, 200 Healthy}. ST-102 changes only Redis tests. The class passed alone straight after, 2/2. This is its third sighting under a gate's load.
- **Seen again:** ST-108's gate, on 2026-12-05 (`story/st-108`, tip bc1fcc61; `.claude/worktrees/st-108/artifacts/gate-final.log`), with other worktrees' gates running: Docs `HealthEndpointsTests.WithTheStoreReachable_ReadinessPasses_AndReportsHealthyFromItsThirdPassingRun`, "Expected probes to be equal to ...". ST-108 moves only tests. The class passed alone straight after, 3/3.
- **Taken up:** Redis `ResetRecoveryScenarioTests.Scn504` and `RecurringScaleTests`, which failed in both of ST-076's gates, are ST-102 (2026-12-04).
- **Fixed:** the PostgreSQL `ThrottleRaceTests...RetriesIncluded(kind: Sliding, windowMs: 1500)` case, also listed here, failed again in the dependency update's gate on 2026-12-19. Its 4.5-second run let the 1.5-second windows admit only about one start beyond the 8 jobs, so on a loaded machine no retry started. The run now goes on until a retry has started.
- **If it comes back:** for ReplicationTests, compare against its earlier fix in ST-059.

### SQL Server: `ClaimCostTests.ClaimingAndCompletingAJob_With60000JobsEnqueued_DoesAsManyLogicalReadsAsWith2000`

- **Seen:** once, in ST-102's gate on 2026-12-04 (`story/st-102`, tip 2108c44c on main 9cf03c12). The log is `.claude/worktrees/st-102/artifacts/gate-final.log`.
- **Failure:** "Expected [2] to be empty because a claim and a completion seek the same few entries whatever the backlog" (`ClaimCostTests.cs:48`). The check compares the logical reads per execution of each statement at 2,000 jobs enqueued with those at 60,000. The statement over the allowance was the claim's `UPDATE [bellhop].jobs SET state = 2, …`: 569 reads in 20 executions at 2,000, against 671 at 60,000, 5.1 more per execution where the allowance (`Slack`) is 5. Several others also read a little more at 60,000, within the allowance: the pick 136 to 184, the completion's update 623 to 654.
- **Known:**
  - ST-102 changes only Redis tests.
  - Rerun alone straight after, the class first hit a SQL Server container start crash ("stopped while it was starting", exit 1, sqlpal.dll; the kind already recorded by ST-101). Its retry passed, 1/1 (`artifacts/st102-recheck-ClaimCostTests-2.log` in that worktree).
  - Not investigated.
- **If it comes back:** compare the per-statement reads at both sizes in the message. A plan that changes under load (statistics updated part way, a parallel plan) would show as one statement's reads growing with the backlog.

### PostgreSQL: `ClaimCostTests.ClaimingAndCompletingAJob_With60000JobsEnqueued_ReadsAsManyBuffersAsWith2000`, the sibling of the SQL Server entry above

- **Seen:** once, in ST-103's gate on 2026-12-04 (`story/st-103`, tip 12901ec6 on main d7879bda). The log is `.claude/worktrees/st-103/artifacts/gate-final.log`.
- **Failure:** "Expected string.Join(Environment.NewLine, grown) to be empty because a claim and a completion read the same few pages of indexes whatever the backlog". `ClaimUnthrottledJob` read 54 buffers at 2,000 jobs and 70 at 60,000; `HasClaimableJob` (2 and 2), `TakeConcurrencyLimitsIfLimited` (4 and 4) and `ClaimJob` (29 and 29) did not grow.
- **Known:** ST-103 changes no store code. The class passed 3/3 when run alone straight after (`artifacts/st103-recheck-pg-ClaimCostTests.log` in that worktree). Not investigated. With the SQL Server entry above, both stores' claim-cost checks have now failed once each under a gate's load, each on the claim's statement.
- **If it comes back:** compare the claim's plan at both sizes under load (a plan or statistics change part way through), as for the SQL Server entry.

### Test support: `JobNode` declares an hourly recurring job by default

- **Seen:** on 2026-12-03, as the cause of `TransactionalEnqueueNodeTests` finding one job more than committed in ST-073's gate 1. The same flake was then shown, by injection, in `BulkEnqueueTests`, `RecurringWriteStoreTests` and `ThrottleNodeTests`. All four are fixed.
- **Known:** `JobNode.StartAsync` registers `AttributedJob` unless told `attributedJob: false`, and with it the recurring jobs "hourly" (`0 * * * *`) and "nightly" (`0 3 * * *`) in `attribute-queue`. When the store's clock passes the top of the hour while a test's worker nodes run, a trigger pass stores one occurrence job there, which no default worker claims. A test that counts every row of `bellhop.jobs`, groups every row by its payload, or waits for every row to end then fails, but only in a test that spans the hour. To prove one, set the hourly job's `next_run_at` to `date_trunc('hour', statement_timestamp())` and run `JobNode.RunTriggersAsync` on the workers.
- **Idea, not done:** make `attributedJob` default to false, so only the tests that need `AttributedJob` or its recurring jobs ask for it. That touches every test that relies on it today, so it was left for a story of its own.
- **If it comes back:** a test with worker nodes that fails with one extra row, a null payload field, or a wait for every job to end, is this. Start its nodes with `attributedJob: false`, or, in a recurring test, count the declared jobs' occurrences too.

### Redis: `WakeupShutdownTests.DisposingDuringAnOutage_OnTheApplicationsMultiplexer_DoesNotWaitForRedis`, a port taken while the container was stopped

- **Seen:** once, in a whole Bellhop.Redis.Tests run on Valkey 9.0 on ST-062's branch, on 2026-12-03 (`artifacts/st062-tier1-run1.log`).
- **Failure:** "docker start exited with 1: ... ports are not available: exposing port TCP 127.0.0.1:52258 ... bind: Only one usage of each socket address" (`RedisServer.StartStoppedContainerAsync`, from `NotificationShutdownTests.cs:53`, the class's name before ST-130).
- **Known:** a dedicated container keeps its port across a stop so its clients reconnect to the same address; while it was stopped, another connection of the run took the port. It is the test support's port choice, not the product. Not seen again in the later runs.
- **If it comes back:** have the dedicated server reserve its port, or retry the start with a wait, as the topology fixture retries a taken port.

### Redis: `MemoryFootprintTests.ANodesHeap_DoesNotGrowWithTheJobsStored_OnlyWithTheJobsInFlight` in Debug runs

- **Seen:** on 2026-12-03, on ST-062's branch, in Debug runs of the class alone: 2 of 4 failed with ST-062's change to the seed script, and 1 of 3 without it.
- **Failure:** the node's heap above its baseline by more than the 768 KB tolerance: once 4.7 MB with the history stored, once about 2.8 MB for both history and backlog after a low baseline.
- **Known:** it passed in every Release whole-project run and in the gate. The sampling seems sensitive to what the node and the runtime keep during the measured window in Debug.
- **Seen again:** in ST-136's gate on 2026-12-23, a Release run on net10.0, by 6 KB. Alone in Debug on net10.0, `main` failed 2 of 6 and ST-136's branch 1 of 3.
- **If it comes back:** record the baseline and each sample with the GC's own counts, and check whether a forced full collection before each sample steadies them.

### Redis: `NotificationConformanceTests.DueDeliveries_ArePendingOnesDueByTheStoresClock_EarliestDueFirstThenById_UpToTheCount`

- **Seen:** once, on 2026-12-03, in a whole Bellhop.Redis.Tests run on ST-061's branch (`story/st-061`, tip 440cab5f's parent). The log is `.claude/worktrees/st-061/artifacts/st061-redis-tests-full.log`.
- **Failure:** "Expected (DueIdsAsync(store, 10)) to be equal to {3L, 4L} because only pending deliveries that are due are read; sent, failed and suppressed ones never, but found empty collection." This is the check's first read of due deliveries (`NotificationStoreChecks.cs`).
- **Known:**
  - ST-061 changes nothing under notifications.
  - The class passed 20/20 in a filtered run right after, and the check passed in ST-061's gate and in a second whole run.
  - An empty first read suggests the deliveries' due time was after the store's clock at the read, under the whole project's load.
- **If it comes back:** compare the due time the create wrote with the TIME the read used; check whether the conformance store's time offset is applied to both.

### Redis: `ReconcilingHostTests.AnIdleWorker_WritesAMissingMarker_WithinOnePollInterval`

- **Seen:** once, in ST-077's gate on 2026-12-04 (`story/st-077`, tip 224154d3 on main f76e96c5). The log is `.claude/worktrees/st-077/artifacts/gate-final.log` (line 467).
- **Failure:** "Expected elapsed to be less than or equal to 1s and 100ms because the claim loop reads the marker every PollInterval, but found 1s and 200ms" (`ReconcilingHostTests.cs:43`). The idle worker wrote the missing marker one 100 ms step later than the test allows.
- **Known:**
  - ST-077 changes nothing under `src/` and no Redis test.
  - The class passed alone straight after the gate, 7 of 7, three times (`artifacts/gate-recheck-ReconcilingHostTests*.log` in that worktree).
  - The bound is one PollInterval plus one step. A claim pass that starts just before the marker is removed, or a slow step under the gate's load, can take one step more.
- **If it comes back:** decide whether LIV-501's "within one poll interval" allows one step of the test's stepping on top, and widen the bound by that step if so.

### PostgreSQL: `DashboardJobsTests.AShutdownRelease_IsReleasedAtShutdown_AndTheNextAttemptReusesItsNumber_AndARequeueStartsAgain`

- **Seen:** ST-060's gate 1, on 2026-12-02. The log is `.claude/worktrees/st-060/artifacts/gate-final.log`.
- **Failure:** "Expected (store.PromoteDueJobsAsync(10, "promoter", Ct)) {empty} to contain Bellhop.Jobs.JobId { Value = "0000000000000000001" }" (`tests/integration/Bellhop.Dashboard.Integration.Tests/TestSupport/JobsApiChecks.cs:476`, through `PostgresJobsApi.RunAsync`).
- **Known:** seen once, and not investigated. ST-060 changes nothing under PostgreSQL or the dashboard. An empty promotion suggests the check ran before the released job's due time by the database's clock.
- **If it comes back:** check whether the test waits for the job's due time by the store's clock before it promotes.

### SQL Server 2025 test container crashes while starting

- **Seen:** eleven times, and a twelfth that may be the same fault (ST-077's acceptance run below).
  - ST-055's gate 1, on 2026-12-02: every SQL Server test failed.
  - ST-063's gate 1, on 2026-12-02: 830 tests of Bellhop.RedisNotifications.Tests failed. The log is `.claude/worktrees/st-063/artifacts/gate-final.log`.
  - A targeted run of the ST-055 follow-up, on 2026-12-02.
  - ST-066's gate, on 2026-12-03: Bellhop.RedisNotifications.Tests again, while Bellhop.SqlServer.Tests started its own container. The log is `.claude/worktrees/st-066/artifacts/gate-final.log`.
  - ST-068's filtered run of `PostgreSqlLaunchConformanceTests` (Bellhop.RedisNotifications.Tests), on 2026-12-03, about 16:00. As far as is known, it was the only SQL Server run going, which would make this a single container start, not two at once. Its crash report gave "Reason: 0x00000002", but the stack frames were not kept. An immediate rerun passed.
  - ST-075's filtered run of `PagedReadConformanceTests` (Bellhop.SqlServer.Tests), on 2026-12-04 at 07:11:08. The crash report's Reason and Stack were lost to an output filter on the run's log. The retry passed.
  - ST-075's gate, on 2026-12-04 at 11:29:18 (`story/st-075`, tip 6a7f3551 on main 34a2a1dc): 1,008 tests of Bellhop.RedisNotifications.Tests, while Bellhop.SqlServer.Tests ran with its own container and passed. The log is `.claude/worktrees/st-075/artifacts/gate-final.log` (line 221 on). The crash report was kept: "Reason: 0x00000002", parameter [0] 0x10010, thread 37 of process 11 (sqlservr), a stack through `sqlpal.dll` into `lsasrv.dll` and `lsass.exe`, SQLPAL's own LSA. The error log did not exist yet.
  - ST-101's filtered runs of Bellhop.SqlServer.Tests, twice on 2026-12-04 (`story/st-101` on main 34a2a1dc). Each time it was the only SQL Server container, and a rerun straight after passed. The two crash reports are identical.
    - The crashes: `JobLogConformanceTests` run 10 of 10 at 09:41:13, and `PromotionConformanceReadCommittedSnapshotTests` run 6 of 10 at 09:46:08.
    - Each report: "Reason: 0x00000002", "Parameters: 0x1002db7f0 [0] 0x10010", sqlservr (process 11), thread 37.
    - The stack runs from lsass.exe through lsasrv.dll and ntdll.dll into sqlpal.dll, all inside the image's Windows layer. Each container exited 1 without writing an errorlog.
    - Docker Desktop has 63 GB and 24 CPUs (WSL2 kernel 6.18.58.1), so memory pressure is unlikely.
    - Both times, another worktree's postgres:18-alpine container was starting or running. This is a correlation only.
    - The logs are `.claude/worktrees/st-101/artifacts/st101-run-JobLogConformanceTests-10-crashed.log` and `st101-run-PromotionConformanceReadCommittedSnapshotTests-6-crashed.log` beside it.
  - ST-076's gate 1, on 2026-12-04 at 14:55:48 (`story/st-076`, tip 0c429944 on main 0a74904c): 1,008 tests of Bellhop.RedisNotifications.Tests, while Bellhop.SqlServer.Tests ran with its own container and passed. The crash report again gave "Reason: 0x00000002" and a stack from lsass.exe through lsasrv.dll, samsrv.dll and ntdll.dll into sqlpal.dll. The log is `.claude/worktrees/st-076/artifacts/gate-final.log` (line 342 on).
  - ST-077's acceptance run on SQL Server, on 2026-12-04 at about 20:00 (`story/st-077` on main 1ae4affd, packages 1.0.0-rc.1). `BoundaryTests` started its own container, the only SQL Server container running, and it "accepted no login within 00:03:00: SqlException 1225" (connection refused). The acceptance harness's container start (`UpgradeStore`) keeps no crash report, so whether sqlservr crashed or was still starting is not known. The class retried alone straight after passed, 1/1. The logs are `.claude/worktrees/st-077/artifacts/final-sqlserver-m2.log` (line 18 on) and `final-sqlserver-boundary-retry.log` beside it.
  - ST-105's gate, on 2026-12-04 at 21:59:40 (`story/st-105`, tip 2489ebe3 on main 68a55f32): 1,008 tests of Bellhop.RedisNotifications.Tests failed, while Bellhop.SqlServer.Tests ran with its own container and passed. The crash report gave "Reason: 0x00000002" again, with a stack through sqlpal.dll and ntdll.dll. The project rerun alone straight after passed, 1004 passed and 4 skipped. The logs are `.claude/worktrees/st-105/artifacts/gate-final.log` (line 467 on) and `st105-redisnotifications-alone.log` beside it.
  - The dependency update's gate 2, on 2026-12-19 at about 17:09 (main, after 67d75252): two starts crashed, failing 1,008 tests of Bellhop.RedisNotifications.Tests (net11.0) and 821 of Bellhop.SqlServer.Tests (net10.0). Each suite's other target ran its own container and passed. The crash report gave "Reason: 0x00000002" again. The log is `artifacts/deps-update-gate-2.log`.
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
- **Seen again:** a third sibling, in ST-108's gate on 2026-12-05 (`story/st-108`, tip bc1fcc61; `.claude/worktrees/st-108/artifacts/gate-final.log`): `ASameOriginRedirectThatWouldTurnThePostIntoAGet_IsNotFollowed_SoTheMessageIsNeverDropped_AndItIsARejection(type: Webhook, status: "303")`, whose delivery's LastError was "... channel did not answer within 10 s." instead of the 303 rejection, under other worktrees' gates. ST-108 moves only tests. The class passed alone straight after, 60/60 three times.
- **Seen again:** a fourth sibling, in the dependency update's gate 2 on 2026-12-19 (net11.0): `ALoopbackHostThatIsItselfAnAllowlistEntry_IsSentTo(type: Webhook, host: "127.0.0.1")`, "Expected (delivery.State, delivery.Attempts) to be (Sent, 1), but found (Pending, 1)" (`ChannelOutboundRulesTests.cs:108`), the read-between-writes shape of `ChannelHttpClientTests` above. It passed in that update's gate 1 and alone three times straight after, on both targets. The owner deferred it on 2026-12-19. The log is `artifacts/deps-update-gate-2.log`.
- **Seen again:** the third sibling with status "302", in a rerun of the core integration tests alone after ST-135's gate, on 2026-12-22 (net10.0, main 57c2ab4e): LastError was "... channel did not answer within 10 s." 96 ms into the test, so the fake clock passed the timeout before the answer came. The class then passed 10 of 10 alone. The log is `artifacts/rerun-core.log`.
- **If it comes back:** check whether the sender ran at all in the 30 s (its loop, its clock) before treating it as the read-between-writes shape above.

### Core: `Nodes.CancelledLeaseTests.LeaseLostRunOfAJobCancelledOnRecovery_IsFencedWhenThePartitionHeals_AndItsAttemptRecordsTheLostLease`

- **Seen:** once, in the dependency update's gate 2 on 2026-12-19 (net11.0, main after 67d75252). The log is `artifacts/deps-update-gate-2.log`.
- **Failure:** "Expected n1.Clock.GetUtcNow() to be on or before <2026-11-10 09:00:23 +0h> because the slot came back when the heartbeat was refused, but it was <2026-11-10 09:00:25 +0h>" (`CancelledLeaseTests.cs:126`).
- **Known:** the node's fake clock had moved 2 s past the point the test expects the slot back by, so under the gate's load the test drove the clock on before the slot was seen to return. It passed in that update's gate 1 and alone three times straight after, on both targets. The update changes no product code. Not investigated; the owner deferred it on 2026-12-19.
- **If it comes back:** check whether the test advances the clock while it waits for the slot, rather than waiting on the slot at a fixed time.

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

### Acceptance: `DashboardBrowser.cs` expects an outdated dashboard

- **Seen:** on 2026-12-04, while ST-070 added the tags and throttles pages; not as a failing run.
- **Known:**
  - `tests/e2e/Bellhop.Acceptance.E2E.Tests/TestSupport/DashboardBrowser.cs` expects 6 navigation links. Main already had 8 before ST-070 (Overview, Jobs, Recurring, Dead letters, Queues, Nodes, Notifications, Launch, and API keys where keys are accepted); ST-070 makes it 10.
  - Its `Ready` selector also lacks the markers of the nodes, launch, tags and throttles pages, so changing the count alone would not fix it.
  - It runs only with `BELLHOP_ACCEPTANCE=1`, and CI sets that only for the traits NFR-57, TECH-105 and NFR-18, which DashboardRunTests does not carry; so neither the gate nor CI runs it. It was not run here.
- **Next step:** take the links and the Ready markers from `tests/e2e/Bellhop.Dashboard.E2E.Tests/Browser/DashboardPages.cs`, which the dashboard's own browser tests keep up to date, and run the acceptance dashboard tests once with Docker.

### Acceptance: `DashboardRunTests.EveryPageAndAction_IsReachedAndOperatedWithTheKeyboardAlone_WithAVisibleFocus`

- **Seen:** once, in ST-108's opt-in acceptance run on 2026-12-05 (`story/st-108`, at 0919bd24 with the comment fixes of bc1fcc61). The record is `.claude/worktrees/st-108/artifacts/acceptance/dashboard-keyboard-postgres/record.md`.
- **Failure:** on `#/dead-letters`, "each control ... is told apart by its description, but items {input#dl-filter-name, input#dl-filter-queue, input#dl-filter-tag, Apply filters, Clear} are not unique": `DashboardBrowser.ControlsAsync` saw the filter form's controls twice.
- **Known:** the other seven DashboardRunTests, the four widths included, passed in the same run. ST-108 renames the acceptance app's job names and touches no dashboard or `DashboardBrowser` code; the filter form (`ui/src/pages/dead-letters-page.tsx`) has one of each control. ST-077 last ran the class, 13 of 13, before ST-075's dashboard changes. Neither the gate nor CI runs it (see the entry above). Not investigated: a read of the controls while the page re-renders its filter form is one guess.


### Dashboard browser: `ThrottlesPageBrowserTests.TheList_IsReadAgainAsTheOverviewChanges_AtMostOnceEveryFifteenSeconds`

- **Seen:** once, in ST-067's gate on 2026-12-04 (`story/st-067`, tip 1703e4dc). The log is `.claude/worktrees/st-067/artifacts/gate-final.log`.
- **Failure:** Playwright: "Cannot fast-forward to the past".
- **Known:** ST-070's test; ST-067 does not touch the throttles page. It passed 3/3 when its class ran alone. Not investigated.
- **If it comes back:** check whether the test moves the browser clock to an instant the page's own clock has already passed under load.

### Test support: `Bellhop.Packaging.Tests` packs `src/` twice at once without BELLHOP_PACKAGES_DIR

- **Seen:** once, in ST-101's run of Bellhop.Packaging.Tests on 2026-12-04 (`story/st-101`, tip 501b9420). The log is `.claude/worktrees/st-101/artifacts/st101-packaging.log`.
- **Failure:** 15 of 185 tests failed: "Class fixture type 'Bellhop.Packaging.Tests.PackedPackages' threw in its constructor". `dotnet pack` of `src/Bellhop.EntityFrameworkCore` failed: "The process cannot access the file '…\artifacts\obj\Bellhop.EntityFrameworkCore\Release\Bellhop.EntityFrameworkCore.0.1.0-preview.1.nuspec' because it is being used by another process".
- **Known:**
  - From reading the code, not proven by a forced run: `AnalyzerPackageTests` and `ShippedPackagesTests` each take `IClassFixture<PackedPackages>`, so xUnit builds one fixture per class, and the two classes run in parallel.
  - Without BELLHOP_PACKAGES_DIR, each fixture packs every project into the same `artifacts/obj`, so two packs of one project can collide.
  - The gate sets BELLHOP_PACKAGES_DIR and is not exposed. CLAUDE.md's `dotnet test` of the project without it is.
  - With the packages packed first, as eng/gate.sh does, the same build passed 185 of 185.
- **If it comes back:** share one fixture between the two classes (an `ICollectionFixture` in one collection), or serialise the packs.

### Core: `Execution.ClaimAndRunTests.SuccessWriteThatKeepsFailing_IsGivenUpWhenTheLeaseRunsOut_AndOnlyThenIsTheSlotFree(pollInterval: null, leaseDuration: "00:00:01")`

- **Seen:** once, in ST-101's second gate on 2026-12-04 (`story/st-101`, tip 539a86d9 on main ca5e18a5). The log is `.claude/worktrees/st-101/artifacts/gate-final.log`.
- **Failure:** "Expected store.CompletionCalls to be greater than 1 because the write is tried again, at the latest when the lease ends, but found 1" (`ClaimAndRunTests.cs:691`), after 168 ms.
- **Known:** ST-101 changes no core execution code or this test. The class passed 28 of 28 when run again on its own. Not investigated; the 1 s lease case suggests the test read the call count before the retry it expects was due.
- **Seen again:** ST-137's gate, on 2026-12-23, with another message: "Expected node.Logged("JobCompletionLeaseRenewed") to contain a single item, but the collection is empty". It then failed alone too: twice of two runs on `story/st-137` (net10.0 and net11.0), and in one of the two runs on its parent ae8fa6a8.
- **If it comes back:** check what the test waits for before it reads `CompletionCalls`, and whether the retry can fall after that read under load.

### SQL Server: `DeadlockRetryStoreTests.ACallMadeADeadlocksVictimOnEveryRun_FailsWithTheDeadlock_AfterTheDeadlockRetries(call: "batch")`, a deadlock in the test database's cleanup

- **Seen:** in ST-101's second gate on 2026-12-04 (`story/st-101`, tip 539a86d9 on main ca5e18a5). The log is `.claude/worktrees/st-101/artifacts/gate-final.log`. ST-096's notes record the same test's `requeue` case failing in ST-055's gate 3 and ST-096's gate, with another message.
- **Failure:** a `SqlException` "Transaction (Process ID 113) was deadlocked on lock resources with another process and has been chosen as the deadlock victim", thrown from `TestDatabase.DisposeAsync` (`TestDatabase.cs:225`), so after the test's own checks, while the test database was being dropped.
- **Known:** ST-101 changes no SQL Server store code and not `TestDatabase`. The class passed 5 of 5 when run again on its own. The test makes the store a deadlock's victim on purpose; a session it left behind may still hold locks when the cleanup runs.
- **If it comes back:** check which session the cleanup deadlocks with, and whether the test's forcing session is closed before `DisposeAsync`.
- **Seen again, in another test:** ST-103's gate on 2026-12-04 (`story/st-103`, tip 12901ec6 on main d7879bda), as `RedisNotifications.Tests` `Conformance.SqlServerApiKeyConformanceTests.RevokesRacingAnExpire_LeaveTheKeyRevokedOrExpired_AsExactlyOneCallAnswered`: the same deadlock-victim `SqlException` from `TestDatabase.DisposeAsync` (`TestDatabase.cs:225`), through `SqlServerConformanceStore.DisposeAsyncCore`, after the test's checks. The log is `.claude/worktrees/st-103/artifacts/gate-final.log`. ST-103 changes no store or test-support code. Not rerun alone, as SQL Server tests run only inside a gate. So the cleanup's deadlock is not specific to `DeadlockRetryStoreTests`: a racing conformance check can leave sessions that the drop deadlocks with too.

### SQL Server: outcome paths that still lock an occurrence's job before its recurring job

- **Seen:** ST-104's deadlock graphs on 2026-12-04 (`.claude/worktrees/st-104/artifacts/st104-deadlocks/graphs3.xml` and `graphs3-summary.txt`). ST-104 fixed the lock order only for the paths the graphs proved: `MarkSucceeded`, `MarkJobFailed` and `MarkJobCancelled` now lock the occurrence's `recurring_jobs` row before its job (`StoreSql.LockOutcomeHolder`), which is the recurring trigger's order.
- **Still in the old order:**
  - `CancelJob` and `RecoverExpiredLeases` lock the job first, and `RecordOutcomes` then reads the recurring job (its holder check). When either finishes an occurrence's job while that name's trigger writes, the two can deadlock the way the success did before ST-104. No graph shows it: the burst's lease recovery found nothing expired.
  - `GetDueRecurringJobs` takes the `recurring_jobs_next_run` key and then the row, while `ReplaceRecurringJob` takes the row and then the key. One graph of 43 showed it, beside the success and trigger pair.
- **Known:** all three are retried by the store's deadlock retries (4101), and none holds a run's lease, so a deadlock costs a retry, not a run. That is why ST-104 left them.
- **Decided:** deferred on 2026-12-04. If 4101 for "lease recovery", "job cancel" or "due recurring jobs read" shows in an acceptance run or production logs, give them `LockOutcomeHolder`'s order (or, for the due read, read the index alone as `GetOpenOccurrences` now does) and capture graphs first.

## Redis read costs, owner decision

Reads of the Redis store that ST-075's inventory at 1M jobs found to grow with the store. Each needs a new index or counter in the key layout, so each is the owner's call. `InventoryCommandTests` skips their cases with the measured numbers (`InventoryCases.NoCreatedIndex` and `TagOutcomesReadEveryJob` in `tests/integration/Bellhop.Redis.Integration.Tests/TestSupport`).

### Redis: a jobs page filtered by `before` reads past every newer job

- **Seen:** ST-075's `InventoryCommandTests` on Redis, at 1M jobs, on 2026-12-04.
- **Cost:** Redis has no created-time index. A page of the jobs list or the dead letters filtered by `before` walks its driving index from the newest job and reads each job's hash to check the time (`RedisJobStore.QueryJobsAsync`, `QueryDeadLetteredJobsAsync`): 201k entries and 102k commands for one page at 1M jobs.
- **Known:** a time index would not help on its own. Pages are ordered by sequence number, and node clocks do not follow that order, so a page cannot be read from a time-scored set and keep the list's order. The SQL stores have the same kind of trade for a range given alone (a broad range reads every job in it, docs/production.md).
- **Decision needed:** whether to bound the walk, order such pages by time, or accept the cost and say so in production.md.

### Redis: the tags page reads every job of each listed tag

- **Seen:** ST-075's `InventoryCommandTests` on Redis, on 2026-12-04.
- **Cost:** the page counts each listed tag's Succeeded and DeadLettered jobs by reading the state of every job of the tag, one HGET per job of each listed tag (`RedisJobStore.GetTagSummariesAsync`, `CountOutcomesAsync`): 74k commands for one page of tags at 100k jobs.
- **Known:** the SQL stores also probe each tagged job of the page, through an index entry and a lookup of the job, but in one statement; Redis sends a command per job. The page reads its counts only when it opens, after its actions and on Refresh. Counters per tag and outcome, kept by the scripts that change a job's state, would make it a read per tag. That is the decision ST-070's Notes leave open (tag counts as counters, a write on every state change on every store), and the same one as counters for the overview's counts by state.
- **Decision needed:** counters, or a cap on the jobs counted per tag, or accept the cost.

### SQL Server: `UniqueKeyConformanceReadCommittedSnapshotTests.ManySchedulesWithOneKeyUnderReplaceSchedule_StoreOneScheduledJob_AndEveryOtherAnswerReschedulesIt`, a create that ran out of deadlock retries

- **Seen:** once, in ST-135's gate on 2026-12-21 (net10.0, main dc397ff5). The log is `artifacts/gate-st135.log`.
- **Failure:** a `SqlException` "Transaction (Process ID 144) was deadlocked on lock resources with another process and has been chosen as the deadlock victim" from `RunCreateJobAsync`, after 24 s. The store runs a deadlocked create at most 5 times (`_maxDeadlockAttempts`), so one create lost every time.
- **Known:** ST-130 to ST-135 do not change the create's code or SQL. The class passed 5 of 5 alone straight after. Not investigated.
- **If it comes back:** take the deadlock graph and fix the lock order of the create that reschedules, rather than raising the retries.

### PostgreSQL: `NotificationEvaluationStoreTests.FailuresOutsideTheWindow_DoNotCount`, no free local port

- **Seen:** once, in the same gate (net10.0).
- **Failure:** `SocketException` "Only one usage of each socket address ... is normally permitted" on connecting to the container: the machine had no free ephemeral port while every suite ran at once.
- **Known:** the class passed 64 of 64 alone straight after.
- **If it comes back:** count the connections the suites open, and pool or serialise the greediest one.

### Redis tests: the harness's TECH-59 check fails when MONITOR stamps a script well before the time it carries

- **Seen:** ST-137's gate, on 2026-12-23, in 16 tests of unrelated classes (`CleanupBatchTests`, `NotificationConformanceTests`, `GenerationMarkerScriptTests` and others), and again when a few of them ran alone. The parent commit ae8fa6a8 fails the same way: 2 of 20 tests.
- **Failure:** "The test's store broke 1 rule(s) of the Redis store: TECH-59: ARGV[1] is 1797996381508444, not the reply of a TIME sent on the connection before the call (TIME at ..., 1797996381508445)". The tests' own assertions passed.
- **Known:** the failures of a run cluster at the same few server times, and MONITOR stamps the script about 0.4 s before the time it carries. That would fit the Docker VM's clock stepping back between the TIME and its MONITOR line, but 6,000 TIME calls in a row on a container of their own showed no step. The cause is not proven.
- **If it is taken up:** `RecordingChecks.cs:512` refuses a script whose time is later than its own MONITOR stamp by more than a few milliseconds. Find out why the stamp lags by so much more here, then widen the slack or drop that half of the check: `HasTimeNear` already requires the TIME.
