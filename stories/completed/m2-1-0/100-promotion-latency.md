# ST-100 — Start a scheduled job close to its due time when notifications are on

**Milestone:** M2 · **Epic:** m2-1-0 · **Priority:** must · **Depends on:** ST-007, ST-074 · **Kind:** bug

## Context

NFR-6 asks for a median lag from a scheduled job's due instant to its handler's start of under 100 ms with notifications (PostgreSQL LISTEN/NOTIFY, Redis pub/sub), and under 1 s without. ST-074 measured, indicatively on Docker Desktop with 2 CPUs:

| Setup | Median lag |
|---|---|
| PostgreSQL with notifications | 531 ms |
| Redis | 506 ms |
| PostgreSQL without notifications | 1,023 ms |

In every case the lags were spread evenly from about 0 to 1 s.

The cause is in the code, not the machine. `PromotionDuty.RunAsync` (`src/Bellhop/Nodes/PromotionDuty.cs`) promotes due jobs with `PromoteDueJobsAsync`, then waits a whole PollInterval (`Task.Delay(PollInterval)`) unless the batch was full. Nothing wakes it at a job's due instant.

The promotion sends a notification for the jobs it moves, so the claim that follows is immediate. But a job that falls due just after a pass waits for the next one. With the default PollInterval of 1 s, that means up to 1 s, about 500 ms on average, whether or not notifications are on. Without notifications, the promotion's wait and the claim's poll add up, which is why that case also misses its 1 s bound.

ST-007's open question 8 chose to promote on PollInterval. ST-074's Notes ("For the owner", item 1) record the evidence and the options: wake the duty at the earliest due time the store knows of, or promote due jobs as part of the claim.

## Acceptance criteria

- With notifications on, a scheduled job is promoted, and its node woken, within a small, bounded time of its due instant, not up to a PollInterval later. The bound is stated in the Notes and keeps NFR-6's 100 ms median within reach on the reference machine.
- Without notifications, the promotion and the claim together keep the median lag under 1 s with the default PollInterval.
- The store's load stays bounded. An idle node does not query more often than today (NFR-11 and the dashboard's and nodes' idle-load tests stay green). A store with many future jobs is not read on every tick.
- No job is promoted early or promoted twice, on any store. Promotion stays safe across several nodes (the conformance suite's promotion checks, plus any added for the new timing).
- Regression tests on the fake clock: a job due between two passes starts within the new bound, with and without notifications, and fails without the fix.
- ST-074's NFR-6 measures, run once in short mode, show the improvement. The numbers stay indicative on this machine.
- ST-007's open question 8 decision and any spec text it touches are listed in the Notes for the owner to change with refiner-requirements. This story does not edit the specs.

## Notes

Status: done (2026-12-03)

### The cause

`PromotionDuty.RunAsync` promoted due jobs, then waited a whole PollInterval unless the batch was full. Promotion never read a job that was not yet due, and no store member said when the next one would be, so nothing could wake the duty at a due instant. A job due just after a pass waited for the next one: 0 to 1 s with the default PollInterval, about 500 ms at the median, with or without notifications. Without notifications the claim's own poll added another 0 to 1 s.

### What changed

- **The store contract (breaking, before 1.0).** `IJobStore.PromoteDueJobsAsync(int maxCount, TimeSpan lookAhead, string node, CancellationToken ct)` now returns `JobPromotion`: the ids it moved, and `NextDueIn`, the time from the store's own clock reading in that call to the earliest scheduledAt of a Scheduled job or retryAt of a Failed job of its namespace, later than now and not later than now + lookAhead; null when there is none. It is a pacing hint: a job written at the same moment may be missed, and the next pass finds it.
- **Every store reads it in the same call**, with no extra round trip:
  - PostgreSQL: a `next_due` CTE in `PromoteDueJobs`, a trailing row with a null id, two `ORDER BY … LIMIT 1` seeks on `jobs_scheduled` and `jobs_failed`. `pg_notify` still fires once per moved job only.
  - SQL Server: two `TOP (1)` reads after the moves, inside the same batch and TRY, returned as a second result set; `READPAST`, as it is only a hint.
  - SQLite: a `GetNextDueTimes` statement on the same write scope and `@now`.
  - Redis: two `ZRANGEBYSCORE (now until LIMIT 0 1` reads pipelined with the first due reads, awaited with them. Its sets are per namespace.
  - In-memory: a `GetViewBetween` seek of the due set.
  - `RedisNotifyingJobStore` forwards it and still publishes only when jobs moved; the test harness passes a 1 s look-ahead.
- **The duty.** `PromotionDuty` passes lookAhead = PollInterval. After a pass that was not a full batch it waits until the reported due time (`DueWait.For`: rounded up to the millisecond plus 1 ms, at most PollInterval), but no less than `MinimumWait`, 50 ms (or PollInterval when shorter). A failed pass waits PollInterval; a full batch runs again at once, as before. The waiting-occurrences step keeps its PollInterval pace: it runs on a pass that followed a whole PollInterval's wait, once PollInterval has passed since it last ran, or at once after a full batch of its own.
- **One pacing rule for both duties.** `DueWait` (`src/Bellhop/Nodes/DueWait.cs`) holds the rule ST-098 wrote for the recurring trigger; `RecurringTriggerDuty` now calls it (refactor commit, its tests unchanged). The trigger has no floor.
- **SQL Server's promotion pick seeks its filtered indexes** (`INDEX(jobs_scheduled)`, `INDEX(jobs_failed)` on the pick and the next-due reads). Found by this story's cost test, it predates the story: `@now` is a local variable, so the optimizer guessed about 30% of the rows due and scanned the jobs table on every pass, 126 reads per pass next to 2,000 future jobs and 3,658 next to 60,000.

### Decisions

1. **Report the next due time from the promotion call, not from a new member.** A separate "peek" member would add one query to every idle pass, which NFR-10 and this story's idle-load criterion rule out. Agreed with the coordinator before coding. The cost is a breaking change to `IJobStore` and about 60 call sites.
2. **A look-ahead bounds the seek.** The `jobs_scheduled` and `jobs_failed` indexes of PostgreSQL, SQL Server and SQLite do not lead with the namespace, so an unbounded next-due seek in a namespace with no future jobs would read every other namespace's future jobs on every pass. With lookAhead = PollInterval it reads at most what falls due within one PollInterval, as the due sweep already reads past other namespaces' due jobs (production.md). Chosen over namespace-leading indexes, which would need a migration on three stores.
3. **The store measures the wait by its own clock.** `NextDueIn` is a duration from the store's reading in the same statement, so the node never compares its clock with the store's; a job is still promoted only when the store says it is due.
4. **A fixed 50 ms floor between passes**, not a fraction of PollInterval and not an option: due times are per job and unbounded, so dense ones would otherwise make a node pass far more than once per PollInterval. It bounds a node to 20 passes a second while due times are dense, well inside the 100 ms median. It also stops a node whose clock runs ahead of the store's from spinning.
5. **No in-process wake of the claim loop.** Without notifications, promotion at the due instant leaves only the claim's poll, a median of about half a PollInterval, inside NFR-6's bound. Agreed with the coordinator.
6. **The waiting-occurrences step is paced apart** (review finding): it gains nothing from a due time, so running it on every due-time pass would double the store calls while due times are dense.
7. **SQL Server: index hints over `OPTION (RECOMPILE)`**, which would compile the batch on every pass. Forced parameterization does not touch statements that reference variables, so the filtered indexes stay usable.

### The bound

With notifications, a job is promoted, and its node woken, within **max(50 ms, timer resolution) plus one pass** of its due instant, when the job was stored before the pass that preceded its due instant. In the usual case, due instants more than 50 ms apart, it is the timer's resolution (about 1 ms on Linux, up to about 15.6 ms on Windows) plus the pass. Limits, all bounded by PollInterval as before:

- A job written after a pass and due before that pass's wait ends (a delay or retry delay shorter than PollInterval, or a schedule replaced by an earlier one) is found by the next pass, up to a PollInterval late.
- Two jobs due less than 50 ms apart: the second waits for the floor.
- A timer that fires early, which a Windows tick can make up to about 15.6 ms early, finds the job not yet due and costs one floor, 50 ms.
- A job another transaction is writing during the next-due read (SQL Server's READPAST, PostgreSQL's snapshot) is found at the next pass.

### Blast radius (mapped before the change)

- **Contract:** `IJobStore.PromoteDueJobsAsync`, its five implementations, `RedisNotifyingJobStore`, `BellhopTestHarness`, the conformance package's checks and every test double and test call site (96 files in the branch). Third-party stores must change; there is no API baseline before 1.0.
- **Idle load (NFR-10, NFR-11):** an idle node, or one whose next job is due beyond PollInterval, gets a null `NextDueIn` and makes exactly today's calls: one promotion and one occurrences step per PollInterval. Pinned by `PromotionTests` (idle theory, early-timer test) and the dashboard's `IdleLoadTests`.
- **Several nodes:** every node gets the same `NextDueIn` and wakes at the same instant; each store's promotion is still one atomic step per job (SKIP LOCKED, UPDLOCK READPAST, SQLite's write lock, Redis scripts), so each job is promoted once. A new cross-store race check covers it.
- **Notifications:** PostgreSQL's promotion still sends `pg_notify` per moved job; Redis's wake still publishes after moved jobs. SQL Server and SQLite poll; the earlier promotion helps them too.
- **The recurring trigger:** now paced by `DueWait`, behaviour unchanged.

### Tests

- `DueWaitTests`, `JobPromotionTests`.
- `PromotionTests` (fake clock, timers named by the duty that started them): a job due between passes is promoted within 2 ms of its due instant; with pushed news its claim follows at once; without, it is enqueued before the next claim poll and claimed at it; the 50 ms floor; idle load exact with and without jobs beyond the look-ahead, and lookAhead = PollInterval; the store's clock behind the node's (never early, no spin); a failed pass waits PollInterval; a store returning no result is a failed pass; the occurrences step's pacing (dense due times, early timer, full batch, failure). Each fails with the old wait, or with the mutation named in its commit.
- `PromotionConformance`, a new area on every store (in-memory, SQLite, PostgreSQL, SQL Server and its RCSI variant, Redis, and RedisNotifications over PostgreSQL and SQL Server, plus the acceptance apps): null with nothing ahead; the earliest of scheduled and retry; the look-ahead boundary inclusive and exclusive; `TimeSpan.MaxValue`; zero or negative refused; cancelled, enqueued, processing, succeeded and deleted jobs ignored; a full batch; jobs due exactly at the store's time promoted; a race of 8 callers over 4 nodes promoting each job once. `NamespaceConformance`: a namespace's next due time never reports another's jobs. Three broken stores in `ConformanceMutationTests` fail the suites.
- `PromotionCostTests` on PostgreSQL (buffers), SQLite (pages, VM steps) and SQL Server (logical reads per statement): a pass in a namespace with no jobs, next to one with 2,000 and then 60,000 future jobs, reads the same within ST-099's slack. Without the look-ahead's end, SQLite went from 453 to 25,600 pages per pass. Redis needs none: its sets are per namespace.

### Review changes

- **dotnet-code-reviewer**, each fixed in its own commit:
  - Must-fix: a test double lost news that arrived before the claim loop waited again, making one test flaky (2 in 77 runs); it now keeps it, as `WaitForWorkAsync`'s contract says. 60 of 60 runs, then 30 of 30, passed.
  - The occurrences step paced apart (decision 6); Redis's next-due reads awaited on the first pass, so a failure leaves none unobserved; DueWait's comment on how early a timer fires; the in-memory seek in log time; the docs on every SQL store's sweeps; SQL Server's READPAST comment; the stack walk that names a timer's starter made opt-in; the namespace check spaced minutes apart for wall-clock stores; the conformance remarks on freezing; a mutation for another namespace's jobs; a brittle call count restated from the floor.
- **Security review** (`main...HEAD`): nothing at confidence 8 or more. Every new value reaches SQL as a typed parameter or Redis as a numeric score; only the quoted schema, enum numbers and constants are interpolated.

### Verified

- **Gate** (`bash eng/gate.sh`, on main 22409f8d, tip 9f321fc7, log `.claude/worktrees/st-100/artifacts/gate-final.log`): 12,933 tests, 12,874 passed, 57 skipped, 2 failed, both in Bellhop.SqlServer.Tests.
  - `ClaimLockingStoreTests.Inspection_TheClaimStatementsPickTheJobWithUpdlockAndReadpast_AndRecordTheClaimInTheSameBatch` was this branch's: it read the SQL text for `WITH (UPDLOCK, READPAST, ROWLOCK)`, which the index hints changed. Its check now expects both hinted forms; folded into the SQL Server fix commit (now 563779fe). The test needs no database and passes. The coordinator ruled no second gate.
  - `JobLogConformanceTests.SetJobProgress_StoresTheFractionMessageAttemptAndTheStoresTime_EachReportReplacingTheLast_AndRefusesInvalidValues` is outside this branch (two progress reports with the same SQL Server time); added to `stories/bugs-to-fix.md` under To watch.
- **Per-commit build:** `git rebase main --exec "bash -o pipefail -c 'dotnet build Bellhop.slnx -c Release -m:4 -v q'"`, all 25 commits build.

- **NFR-6, short mode, once** (`bash eng/benchmark.sh short NFR-6`, commit 9f321fc7, whose production code is 563779fe's, 12 samples each, indicative: Docker Desktop, cpuset 0,1, the same machine as ST-074):

  | Variant | p50 | p90 | max | ST-074 p50 (full) |
  |---|---|---|---|---|
  | PostgreSQL with LISTEN/NOTIFY | 18.5 ms | 21.5 ms | 31.0 ms | 531 ms |
  | Redis pub/sub | 4.8 ms | 7.7 ms | 10.8 ms | 506 ms |
  | PostgreSQL without notifications | 495 ms | 867 ms | 993 ms | 1,023 ms |

  All three pass their bounds; no duplicates. PostgreSQL's notified lag (18 ms) is above Redis's (5 ms); the promotion is the same, so the difference is in the LISTEN connection's delivery or the claim that follows, not investigated here.
- Container classes run one store at a time before the gate: PostgreSQL (PromotionConformance 13, PromotionCostTests, the namespace check 3, NotificationTests 32, JobLifecycleStoreTests 12), Redis (PromotionConformance 13, the namespace check 3, NotificationPublishTests 140, WakeupTests 4, TransitionFaultTests 3), SQL Server (PromotionConformance and its RCSI variant 13 each, PromotionCostTests before and after the fix, the namespace check 3), RedisNotifications (PostgreSQL and SQL Server PromotionConformance 13 each).

### For the owner (spec changes, through refiner-requirements)

1. **ST-007's open question 8 decision changes.** It read: "promotion runs at once when the worker starts, then every PollInterval (1 s by default), and again at once after a full batch". It now reads: promotion runs at once when the worker starts, again at once after a full batch, and otherwise at the next due time the store reported within a PollInterval of the pass, no sooner than 50 ms after the pass and no later than a PollInterval after it. "PollInterval is reused instead of a new option" still holds, and the 50 ms floor is a constant, not an option. No spec item states the promotion interval; ST-007's Notes hold the decision.
2. **The store contract (breaking):** `PromoteDueJobsAsync` takes a look-ahead and returns `JobPromotion` with `NextDueIn`. A store author outside this repository must change; `docs/store-conformance.md` lists the new `PromotionConformance` area. Release notes for 1.0 (ST-076) should say so.
3. **NFR-6:** with this change the measure can pass. Its Notes ("adaptive polling otherwise") could name what was chosen: promotion paced to the next due time; claims still poll at PollInterval without notifications.
4. **NFR-10 (idle store load):** unchanged for an idle node. A node with a job due within PollInterval makes an extra promotion pass at its due time; whether that node counts as idle could be said in the item.
5. **SQL Server's promotion statements name `jobs_scheduled` and `jobs_failed`.** Renaming or dropping either index in a future migration fails every promotion; the conformance suite shows it at once.

### Where to look hardest

- `src/Bellhop.PostgreSql/StoreSql.cs` `PromoteDueJobs`: the trailing row's UNION ALL and `pg_notify` per moved row only.
- `src/Bellhop.SqlServer/StoreSql.cs` `PromoteDueJobs`: the index hints, which fail hard if an index is renamed or dropped (the schema-snapshot tests compare migrations with the script, so they would not catch an index removed from both; every promotion and the conformance suite would); the ticks arithmetic and clamp; READPAST.
- `src/Bellhop/Nodes/PromotionDuty.cs`: the floor and the occurrences pacing, the only logic that decides how often a node reads the store.
- `tests/Bellhop.Tests/TestSupport/TimerRecordingClock.cs`: the opt-in stack walk that tells one duty's timers from another's.
