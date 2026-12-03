# ST-098 — Stop counting a fast schedule's on-time instants as missed

**Milestone:** M2 · **Epic:** m2-1-0 · **Priority:** must · **Depends on:** ST-026, ST-074 · **Kind:** bug

## Context

ST-074's benchmark ran a 1-second cron schedule (6-field form) on PostgreSQL for 600 instants. Five instants never ran, and eight ran just over 1 s late (NFR-8 measured 97.83% on time against 99%). The numbers are indicative: Docker Desktop, 2 CPUs. The cause is in the product, not the machine.

- **The trigger's pacing.** `RecurringTriggerDuty` waits PollInterval after each pass (`Task.Delay(interval)`), so its period is PollInterval plus the pass's own time, slightly over 1 s. About every 2 to 3 minutes, one pass finds two instants of a 1-second schedule due.
- **The rule that drops the instant.** With two or more instants due, the older ones are counted as missed (`DueInstants`; the recurring model's assumption A-3: "the older ones are always missed, which assumes the schedule interval exceeds MisfireThreshold"). REQ-234 and INV-207 say an instant is missed only when the trigger reaches it more than MisfireThreshold (60 s by default) after it fell due. The older instant here was about 1 s late, so it was on time by INV-207 and should have run.
- **The wrong warning.** Each drop logs event 2127 RecurringMissCaughtUp, saying the trigger ran "more than MisfireThreshold (00:01:00) after" the instant, when it ran about 1 s after.

ST-094's Notes already flagged INV-207 against `DueInstants` as an owner item. ST-074 is the first evidence that it drops real runs. Its Notes ("For the owner", item 2) and its result records under `tests/Bellhop.Benchmarks.Tests/Results/` have the evidence.

## Acceptance criteria

- An instant the trigger reaches within MisfireThreshold of its due time is not counted as missed, however many other instants are due in the same pass, for every misfire policy (REQ-217 to REQ-219). Older instants that are still on time are each handled by their policy as on time. Only instants more than MisfireThreshold late are missed.
- Event 2127 is logged only for instants that were really missed, and its text states how late they were.
- The trigger's pacing does not make a schedule faster than PollInterval lose instants. If the fix paces the trigger to the next due instant instead of a fixed delay, the Notes say so and show it keeps every store's single-occurrence guarantee (INV-203, REQ-216 and INV-212, and the write rules of ST-022/ST-026).
  - *Corrected 2026-12-03:* this criterion first cited INV-209, which in `specs/recurring.json` is about recurring jobs defined in configuration. The single-occurrence guarantee is INV-203 (at most one occurrence per due instant), kept by REQ-216's and INV-212's compare-and-set.
- Regression tests on the fake clock, on every store through the conformance suite where the rule lives in the store:
  - a 1-second schedule whose trigger pass finds two and three instants due, all within MisfireThreshold;
  - a mix of on-time and late instants;
  - each misfire policy.

  Each fails without the fix.
- ST-074's NFR-8 measure, run once in short mode, shows no missed instant from this cause.
- The recurring model's assumption A-3 and any spec text that assumed it are listed in the Notes for the owner to change with refiner-requirements. This story does not edit the specs.

## Notes

Status: done (2026-12-03)

### Blast radius (mapped before the change)

- **Where missed versus on time is decided:**
  - `DueInstants.Scan` and `DueInstants.TriggerLandsBefore` (core). This is where the rule lived and where it changed.
  - `RecurringTrigger.Plan`, `Missed`, `RunAll` and `LogMiss`: what each policy creates, the REQ-242 record (`MissedInstants`) and the warnings.
  - `RecurringMissReports.PassedOver`: a pause, removal, orphaning or schedule change misses every overdue instant however recently it fell due (REQ-234's second clause). Used by `RecurringJobManager` (edit, remove, pause) and `RecurringReconciler`. Unchanged: it passes `maxOnTime: int.MaxValue`, and `MissRecordTests` now guards it on a 1-second schedule.
  - Each store's `lands_before` condition. The store judges nothing itself; it only refuses a write that lands after the time the core said its judgement holds until.
  - The benchmark's `CronAccounting`, which counts an instant whose occurrence has no job (skipped by the overlap policy) as missing.
- **Event 2127's callers:** only `RecurringTrigger.LogMiss` logs it, with 2128–2130 beside it. `docs/event-ids.md` documents it, and `MisfireTests` and `ScheduledTriggerTests` assert it. `LogCatalogueTests` and `EventIdCatalogueTests` compare the catalogue with the docs.
- **Misfire policies:** RunOnce, Skip and RunAll (`MisfirePolicy`), all handled in `RecurringTrigger.Plan`, `Missed` and `LogMiss`. `MaxRunAllOccurrences` runs from 1 to `RecurringJobRecord.MaxRunAllLimit` (1000).
- **Each store's single-occurrence guarantee (INV-203):** a trigger write is a compare-and-set on the version read, on the store's clock being before `LandsBefore`, on maintenance being off and on the NextRunAt read having come. The occurrences are decided by the overlap policy in the same write.
  - In-memory: under `_shared.Gate`.
  - PostgreSQL: `StoreSql.ReplaceRecurringJob` on `statement_timestamp()`, in one transaction with the name's advisory lock.
  - SQL Server: the update in `StoreSql` on `SYSUTCDATETIME()`, in one transaction with the occurrence applock.
  - SQLite: `SqliteStoreSql.ReplaceRecurringJob` on the store's `@now`.
  - Redis: `write-recurring.lua` with the generation guard, and `decide-occurrences.lua`.
  - No store changed in this story.

### Decisions and trade-offs

- **Each due instant is judged on its own** (REQ-234, INV-207). The late instants are always a prefix of the due ones and the on-time instants a suffix.
  - Skip creates every on-time instant's occurrence and drops the late ones.
  - RunOnce creates every on-time instant's occurrence. The oldest of them is the catch-up for the late ones (REQ-217's F-9: never a separate catch-up next to an on-time run). With none on time, it creates one occurrence for the newest due instant, as before.
  - RunAll creates every on-time instant's occurrence, even beyond its maximum. On-time instants count toward the maximum (REQ-219's F-9 note), and the most recent late ones fill what is left. With one on-time instant or none, every policy behaves exactly as before.
  - *Assumed:* INV-207 ("whatever the misfire policy") outranks REQ-219's maximum for on-time instants. The alternative, dropping on-time instants past the maximum, would make them neither run nor be missed.
- **One trigger write creates at most 1000 on-time occurrences** (`MaxRunAllLimit`, what the stores already take in one RunAll write).
  - Why: the old rule also kept a write small. Without a limit, a 1-day MisfireThreshold and a 1-second schedule would put 86,401 occurrences in one transaction or one Lua script. ST-026's review flagged exactly that.
  - How: a scan that holds 1000 on-time instants with more due stops (`DueInstants.Partial`). The write moves NextRunAt only to the first instant it left, which is still due, and the trigger runs again at once (MaxPassesAtOnce still bounds it).
  - `TriggerLandsBefore` then ignores that next instant: the write deliberately does not pass it. Its limit is only when the oldest on-time instant turns late.
  - Every late instant falls in the first write, so the late instants of one trigger make one miss record. A later write records a miss only if more instants turned late meanwhile. Each later write starts from the stored NextRunAt, so each instant belongs to exactly one landed write.
- **The miss warnings 2127–2130 state how late:** `{LateBy}` is the store time the trigger judged at, minus the last missed instant, which is the least late of them. All four changed together, so they stay one pattern. 2130 also says the on-time occurrences always run, since they can now take a RunAll trigger past its maximum.
- **The trigger is paced to the next due instant, at most PollInterval** (`TriggerPass`, `RecurringTriggerDuty`).
  - Why: judging each instant on its own was not enough. Under the default overlap policy Skip, two on-time occurrences created by one pass lose the second, because the first one's job is unfinished; the benchmark would still count it as missing. The fixed wait (PollInterval plus the pass's own time) drifts, so a 1-second schedule got two instants in one pass every 2–3 minutes. A schedule faster than PollInterval got several every pass.
  - How: a pass reports the earliest next run of the jobs it wrote whole, or of a job whose next run the store's clock went back before. It converts that to the node's clock from the store time it read and the node's time just after the read. The store read its clock before the call returned, so waking at that distance finds the instant due by the store's clock.
  - The duty waits until then, between zero and PollInterval. It waits PollInterval when it knows no next run, after a failed pass, and after MaxPassesAtOnce passes in a row.
  - The trigger remembers, across passes, the next run of each job it wrote whose next instant was no more than PollInterval away (changed in review). Without that, a pass that wrote only a slower job forgot a fast one. With PollInterval 5 s, B on `*/2 * * * * *` and A on `0,1 * * * * *`, the pass at :01 wrote only A and waited 5 s, so the pass at :06 found three of B's instants. A slower job needs no memory: a pass at most PollInterval late finds one instant of it. An entry is forgotten once the node's clock reaches it (that pass either wrote the job or found another node had), and when the job's write is lost or partial, its plan cannot be built, or it fails. So the memory holds only jobs faster than PollInterval that this node triggers.
  - A positive wait is rounded up to the next whole millisecond and one more is added (changed in review). The runtime's timers take whole milliseconds, truncated, and can fire up to one early, and a pass that woke before its instant would find nothing due.
  - A wait of zero cannot spin: that pass moves the job past the instant. It does not count toward MaxPassesAtOnce: passes back to back then mean the node is behind its schedules, and each lands a write.
  - Cost: a node can now poll more often than PollInterval, at most once per distinct due instant of the jobs it triggers. Cron and interval instants are whole seconds, so that is at most about once a second.
  - Assumed: the store's clock runs at the node's rate between the read and the wake. If it runs slower, or goes back, the woken pass finds nothing due, forgets the entry once the node's clock passes it, and the node falls back to PollInterval for that job until it next writes it.
  - Not covered, for the owner: a node that has not yet triggered a job knows nothing of its next run. That is the case for the job's first instants after it is added or resumed between passes, or after another node won its writes. It finds the job at its next poll, up to PollInterval late, and with PollInterval longer than the schedule's interval that first pass finds several instants, of which overlap Skip runs one. With the default PollInterval of 1 s and whole-second instants it finds at most two. Closing this needs the store to report the earliest NextRunAt that is not due yet, a new `IJobStore` member on all five stores, which is beyond this bug.
- **Why pacing keeps the single-occurrence guarantee (INV-203, REQ-216, INV-212) on every store.** Pacing changes only when a node reads and writes, never what a write does. Every trigger write on all five stores is still the same compare-and-set, listed under the blast radius. So any timing of passes, on any number of nodes, is an interleaving the existing guarantee and its interleaving tests (`RecurringInterleavingTests`, `OverlapProperties`, `OverlapClusterTests`, the conformance suite's `RecurringTriggerChecks`) already cover. A partial write covers the instants from the stored NextRunAt up to the next run it sets, so no two landed writes cover the same instant. No store code or SQL changed.
- **The acceptance criterion's INV-209 citation was corrected** to INV-203, REQ-216 and INV-212. In `specs/recurring.json`, INV-209 is about recurring jobs defined in configuration. Those go through the same trigger, so INV-209 holds too.
- **No conformance check was added.** The rule lives in the core, which hands every store the same kind of write. The one new shape a store sees, a trigger write whose NextRunAt is still due, needs nothing new from a store: each one's condition is on the NextRunAt read, not the one written.

### Review changes

- **dotnet-code-reviewer** (`main...HEAD`): no must-fix. The per-instant rule, RunAll's kept and dropped instants, the miss record and the partial write were all checked and hold. Fixed, each in its own commit:
  - *Should fix 1:* a pass that wrote only a slower job forgot a faster one's next run. The trigger now remembers fast jobs' next runs (see Decisions).
  - *Should fix 2:* a timer could fire a millisecond early. A positive wait is now rounded up plus 1 ms.
  - *Should fix 3:* the stale `MaxRunAllOccurrences` error text and `RecurringAttribute` doc.
  - *Should fix 4:* `docs/options.md` and `docs/concepts.md` now say a worker wakes at each due instant.
  - *Should fix 5:* tests for:
    - a failed pass;
    - a pass longer than the gap to the next instant;
    - a store clock offset from the node's;
    - a write refused once its oldest on-time instant turned late.
  - *Should fix 6:* these Notes.
  - Nits taken:
    - named `TriggerPlan` arguments;
    - a store instant beyond the node's calendar no longer throws;
    - MaxPassesAtOnce's doc covers zero waits;
    - one miss warning across a split trigger.
  - Left: `RecurringMissReports.PassedOver`'s explicit `maxOnTime: int.MaxValue`. It does nothing at a zero threshold, but it says that a pass-over must never stop early.
- **Security review** (`/security-review` on `main...HEAD`): nothing at confidence 8 or more. There is no new trust boundary, store query or SQL. The only new logged value is a computed `TimeSpan`.

### Verified

- **Gate** (`artifacts/gate-final.log`, tip 9e00c9c7 on main dfb34bd4): 12,760 tests, 12,700 passed, 3 failed, 57 skipped. Audit, restore, build and pack passed.
  - **`Bellhop.Docs.Tests` `CitedTestsTests`** (this branch): `docs/concepts.md` cited the misfire test this story renamed. Fixed in its own docs commit: the citation names the new test.
  - **`Bellhop.Dashboard.Tests` `DashboardOperateTests.Pause_…`** (this branch): the check makes its control job due at 08:59:59 while the in-memory store's clock sits on the hour. Under the per-instant rule, 09:00 is on time too, and the check waited for exactly one occurrence. Fixed in two test commits. The check now asserts the exact outcome, computed from the store's time: the next run made due and every hour after it up to the new next run, the first started and the rest skipped by the overlap policy. That is two on the in-memory store and usually one on PostgreSQL's real clock.
  - **`Bellhop.SqlServer.Tests` `RequestRecordingTests.ARequestStillRunningWhenTheRecordingIsRead_IsRecorded`**: outside this branch, already listed in `stories/bugs-to-fix.md`.
  - The coordinator decided against a second gate, because both fixes are test-only. Targeted runs after them, all passing:
    - in-memory `DashboardOperateTests`: 26/26, three times;
    - PostgreSQL `DashboardOperateTests`: 25/25, once, in its own container, removed after;
    - Docs `CitedTestsTests`: 3/3.
- **Per-commit build:** `git rebase main --exec "bash -o pipefail -c 'dotnet build Bellhop.slnx -c Release -m:4 -v q'"` built each of the 14 commits with 0 errors.
- **ST-074's NFR-8, short mode** (`bash eng/benchmark.sh short NFR-8`, at a30e7f58 on main e0917012; `artifacts/benchmarks/20261203T165021Z/` in the worktree):
  - 5 due instants: 5 on time, 0 late, 0 missing, 0 not run, no duplicates, and no RecurringMiss warning.
  - Lag after the due instant: p50 19.5 ms, max 23.5 ms. ST-074's full run had p50 515 ms.
  - Indicative only: Docker Desktop, cpuset 0,1. Short mode covers too few instants to show the drift ST-074 saw over minutes. The fake-clock duty tests carry that proof: a 1-second schedule over 60 passes that each take 40 ms, and PollInterval 5 s.
- **Regressions fail without the fix,** each checked by mutation:
  - The old rule put back in `DueInstants` (an instant is late when a later one is due too): 22 MisfireTests cases and 8 DueInstantsTests cases fail.
  - The fixed wait put back (`WaitFor` returns PollInterval): the fast-schedule and slow-pass duty tests fail.
  - No memory across passes: the two-job duty test and the trigger's memory tests fail.
  - No millisecond margin: the early-timer test fails.
  - No upper clamp, or no MaxPassesAtOnce guard: their own tests fail.
  - The next due left in store time: the clock-offset tests fail.
- **Container classes,** each run alone and its container removed: PostgreSQL `RecurringScaleTests` 4/4 and `NamespaceHostTests` 7/7, after the pacing change, as they count the duty's waits through `TriggerWaitClock`.

### For the owner (spec changes, through refiner-requirements)

- **Recurring A-3** ("with two or more instants due, the older ones are always missed, which assumes the schedule interval exceeds MisfireThreshold") no longer holds. Each instant is late or on time by its own lateness. A-5 ("a trigger creates at most one occurrence") was already loose for RunAll; it is now loose for every policy.
- **REQ-217's F-9 note:** the catch-up merges into the *oldest* on-time occurrence, and the other on-time instants get their own.
- **REQ-218:** "create the occurrence of the most recent due instant only if it is on time" should read "of every due instant that is on time".
- **REQ-219:** on-time instants count toward the maximum but always run, so a RunAll trigger can create more than its maximum (INV-207 wins).
- **REQ-234's notes:** ST-026 asked to add "only the most recent due instant can be on time"; that reading is reversed here.
- **REQ-242's note "One record per trigger":** it still holds. Add that one trigger write creates at most 1000 on-time occurrences and leaves the rest to the next write, which records nothing unless more instants turned late meanwhile.
- **REQ-216:** "advance nextRunAt to the next occurrence after now" is not true of a write that stops at the limit. It advances to the first instant it did not cover, and the next trigger follows at once.
- **ST-026's Notes** (Assumed, and Review changes "Fixed (medium): several on-time instants in one trigger") record the decision this story reverses; they are left as history.

- **Not a spec change, but the owner's call:** a node does not know the next run of a job it has not triggered yet (Decisions, "Not covered"). That means the job's first instants after it is added or resumed, or after another node won its writes. With PollInterval longer than the schedule's interval, the first pass can find several instants, and overlap Skip runs one of them. Closing this needs a new `IJobStore` member that returns the earliest NextRunAt not yet due, on all five stores.
- **ST-100's `DueWait`:** the coordinator has said that whichever of ST-098 and ST-100 lands second converts the other's duty onto the shared helper, in a separate refactor commit. `RecurringTriggerDuty.WaitFor` is self-contained for that.

### Where to look hardest

- `RecurringTrigger.RunAll`: how many late instants it keeps and the last one it drops, against `DueInstants.MostRecent` and `BeforeMostRecent`.
- `DueInstants.TriggerLandsBefore` for a partial scan, and `NextAfterNow` meaning "the first instant not covered" for one.
- `RecurringTrigger.TriggerDueAsync`'s conversion of the store's next run to the node's clock, and `RecurringTriggerDuty.WaitFor`.
- `RecurringTrigger._dueSoon`: what is remembered across passes and when it is forgotten (`Remember`, `Earliest`).
- `OperateApiChecks.Pause_…`: its expected instants are computed from the store's time, which differs between the in-memory store and PostgreSQL.
