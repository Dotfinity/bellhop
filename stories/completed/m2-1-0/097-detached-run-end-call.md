# ST-097 — Send one end call when a run whose lease was lost finishes

**Milestone:** M2 · **Epic:** m2-1-0 · **Priority:** must · **Depends on:** ST-061 · **Kind:** change

## Context

ST-061 found that part of AC-3 cannot hold with the core as it is: REQ-521, scenario SCN-510.

- **What REQ-521 asks.** On Redis, the outcome of a run whose job record was lost in a reset is still recorded. The store writes a minimal record with reason `RecreatedAfterReset`, from the run's end call.
- **What the core does.** Since ST-018, when a renewal is refused, `ClaimLoop.LostLeaseAsync` detaches the run and records `AttemptDetachment.LeaseLost`. The handler runs on, but no end call is ever made.
- **The result.** On Redis, a run whose lease expired during the reconciliation, and which never re-asserted it, ends with no record. REQ-521 holds only when the handler finishes before its next renewal tick.

The owner chose to change the core (2026-12-02): once a detached run's handler finishes, the core sends its end call once, with no retry.

- The SQL stores and the in-memory store refuse that call, because the lease token is stale (INV-128). Nothing changes for them beyond one refused call.
- The Redis store, which remembers the run (ST-061's run memory), uses the call to write REQ-521's minimal record when the job's record is missing after a reset.

### Premise corrected

The second point above is wrong: the core already makes the end call.

- `LostLeaseAsync` only detaches the run and gives its slot back. `RunJobAsync` goes on, and once the handler ends it writes the outcome through `SucceedAsync`, `FailAsync` or `CancelAsync` with the run's own token.
- Existing tests already show the refused end: `CancelledLeaseTests.LeaseLostRunOfAJobCancelledOnRecovery_…` and `DetachmentTests.LeaseLostHandler_ThatThenOutlivesItsTimeout_…` both wait for `JobCompletionRefused`.
- On Redis that end reaches `recreate-run` mode `outcome`, because a refused renewal does not make the store forget the run. So SCN-510 already held.

The coordinator therefore narrowed the story (2026-12-03) to what the owner wanted: prove SCN-510's outcome on Redis end to end, and pin the stale-end race. The core is not changed. Changing today's handling of a detached run's end (its retries, its fallback cancel, its release at shutdown and its log levels) would change M1 behaviour that earlier stories and the jobs specs decided. Those points are listed in the Notes as findings for the owner.

## Acceptance criteria

- On Redis, SCN-510 holds in full and is proved end to end through a worker host:
  - a run's lease expires during the reconciliation without re-asserting;
  - its renewal is then refused, and the core detaches the run;
  - when its handler ends, the end call records the outcome as REQ-521's minimal record.
  ST-061's direct-store test of the partial case is replaced.
- On every store, a stale end never overwrites a live re-claim's record. Every end, progress write and renewal under the old token is refused and leaves the job, its history and its result exactly as the re-claim holds them. A check in `Bellhop.Storage.Conformance` proves this for every store that runs the suite.
- On Redis, the one open case of the stale-end race is pinned by a test of what does hold: a flush that also erases another node's re-claim, followed by the stale run's end. One terminal record, the re-claim's renewal, progress and ends refused, nothing ended twice. The case is listed for the owner.
- No production code changes. Today's detached-run behaviour is listed in the Notes as findings for the owner. ST-061's Notes are corrected where they claim that no end call is made, and its owner item is closed with a pointer here.
- The jobs specs' detachment wording (REQ-191 and the lease-lost rules, findings A-18 and A-20) is checked against today's behaviour. Any change needed is listed in the Notes for the owner to make with refiner-requirements; this story does not edit the specs.

## Notes

Status: done (2026-12-03)

### What was built

No production code changed. Three tests:

- **SCN-510 end to end:** `ResetRecoveryScenarioTests.Scn510_ARunWhoseLeaseExpiredDuringTheReconciliationWithoutReasserting_KeepsItsOutcome_WhenItsDetachedHandlerEnds` (a success and a failure row). How it runs:
  - a worker host runs j1 on a hooked connection, then a FLUSHALL;
  - the hook makes every call that names j1's hash fail before it is sent, until the reconciliation has ended (`StoreReconciled`, store Ready) and j1's remembered lease has passed by the server's clock;
  - once the hook lifts, the next renewal is refused (`LeaseRenewalRefused`), and the core logs `HandlerLostLease` while the handler still runs;
  - on release, the end call writes the minimal record: Succeeded, or DeadLettered for the failure; one history entry, reason `RecreatedAfterReset`, the host's node; 4325 once, after 2089; the run forgotten; no `JobCompletionRefused`.
  - It replaces `RunOutcomeRecordTests.Scn510_…WhenItsHandlerEndsBeforeItsNextRenewal`, which called the store directly and carried the wrong comment that the core never ends a detached run.
- **Conformance, every store:** `ClaimConformance.OnceAnotherNodeReclaimedAJob_EveryWriteUnderTheOldTokenIsRefused_AndLeavesTheReclaimsRecordAsItWas`. `ConformanceMutationTests.AStaleCancelAnsweredAsWritten_FailsTheClaimSuite` shows it fails a store that answers a refused cancel as written (`StaleCancelAcceptingStore`); no other claim check sends a cancel.
  - In each round, a job is claimed on the suite's store, its lease expires and is recovered, and another node's store re-claims it.
  - Then one write under the old token, on the store that made the old claim: succeed, succeed with a result (stores with ResultStorage), retry, dead-letter, cancel, release, set progress or renew.
  - That write is refused and leaves the job (compared in full), its history (strict order) and its result as the re-claim holds them. The re-claim then renews and succeeds.
  - On Redis the old claim's store remembers its run, so this proves that the minimal-record path never fires while the re-claim's record exists.
- **The open race, pinned on Redis:** `RunOutcomeRecordTests.TheStaleEndOfARunWhoseReclaimAFlushAlsoErased_KeepsOneMinimalRecord_AndEveryCallOfTheReclaimIsRefused`. Two worker stores: A's lease expires, the job is recovered, B re-claims it, then a FLUSHALL, then A's end. What holds:
  - one minimal record, Succeeded, `RecreatedAfterReset`, A's node, with one history entry;
  - B's renewal, progress, success and failure are all refused, with no `recreate-run` and no data write;
  - no lease, unique key or concurrency slot is held;
  - both stores have forgotten their runs.
  - The test's comment says it pins an open race, not a wanted outcome.

### Decisions

1. **Narrowed to tests, the core unchanged** (the coordinator, 2026-12-03). The owner approved sending an end call that was not being sent; it was already sent. Removing the detached run's retry, its fallback cancel and its release at shutdown, or lowering its log levels, would change M1 behaviour that ST-017, ST-018 and the jobs specs decided, so these are findings for the owner (below), not changes.
2. **The stale-end race keeps the Redis semantics.** Mode `outcome` writes only while the job's hash is missing, so a re-claim whose record exists is never overwritten (the conformance check, on every store). The case a flush also erases the re-claim is pinned as it behaves and left to the owner; both ways out ST-061 listed change Redis semantics, and the second loses SCN-510's outcome.
3. **SCN-510 through a host, not the store.** The test blocks the run's own calls through a hooked connection instead of pausing the host, so the core's real path (refused renewal, `LostLeaseAsync`, the handler running on, `RunJobAsync`'s end) is what records the outcome.
4. **One round per stale write** in the conformance check (review): on Redis the first refused end forgets the run, so a single round would have met a remembered run only once.

### Blast radius

- **Production:** none. No runtime, event, metric, history, log or store change.
- **`Bellhop.Storage.Conformance` (a published package):** one more public test in `ClaimConformance`, run by every suite that derives it: the in-memory store, SQLite, PostgreSQL, SQL Server (both isolation suites), Redis, the RedisNotifications decorators and the acceptance apps. A third-party store that accepts any write under a token another claim replaced now fails it, which is the point.
- **Tests:** the Redis scenario class's private `WorkerHost` gained an optional multiplexer; one Redis test replaced; one mutation double added.
- **Mapped, unchanged** (for the findings below): the run's end paths in `ClaimLoop` (`SucceedAsync`, `FailAsync` with its fallback `MarkJobCancelledAsync`, `CancelAsync`, all through `RecordAsync` and `EarlierTryMarkedAsync`; the shutdown check's `SettleAtShutdownAsync` with `ReleaseAsync` and `CancelAtShutdownAsync`); `InlineRunner`'s own ends (no lease to lose); what fires only after a write that lands (OnSucceeded/OnFailed/OnDeadLettered/OnCancelled, continuations, `bellhop.jobs.succeeded`/`retried`/`dead_lettered`/`interrupted`, the outcome logs); what fires at the handler's end whatever the write does (`bellhop.jobs.execution.duration`, `bellhop.jobs.failed`, the health failure rate, `JobExecutionFailed`/`JobTimedOut`); and each store's stale-token refusal: the SQL stores and the in-memory store by the token in the write's condition, Redis by the hash's `lease-token` in `EndRunAsync`, or, with the hash missing and the run remembered, mode `outcome`.

### Verified

- Targeted runs, one at a time, by method, after the review fixes: the SCN-510 host test 2/2 (Redis); the conformance check 1/1 on each of the in-memory store, SQLite, Redis and PostgreSQL; the race pin 1/1; the mutation test 1/1. Every touched project builds with 0 warnings.
- Code review (`main...HEAD`): no must-fix; the four should-fix items and the nits are fixed in their own commits (9b10317a, 994fc04c, 186687b7, a84df2ea).
- Security review (`main...HEAD`): nothing found; the diff is tests, the conformance check (constants only, store contract calls only) and story files.
- **Gate** (`bash eng/gate.sh`, tip 368a05ac on main ba07d9b1, after ST-062; log `artifacts/gate-final.log`): 11521 tests, 11471 passed, 50 skipped (the existing capability and opt-in skips), 0 failed. It was the conformance check's first SQL Server run (both isolation suites); it passed.
- **After ST-062's `{_shared}` keys**, before the gate: the SCN-510 host test 2/2, the race pin 1/1 and the Redis conformance check 1/1, filtered.
- **Every commit builds on its own:** `git rebase main --exec "dotnet build Bellhop.slnx -c Release -m:4"`, all 9 commits, each with 0 warnings and 0 errors (`artifacts/st097-commit-builds.log`).
- **Containers:** none of this story's runs is left; `docker ps` is empty.

### Spec wording for the owner (refiner-requirements)

- **jobs A-20** says a node whose run lost its lease "makes no shutdown write for that job". Today it sends a release and then a cancel, both refused (finding 3). Either the code skips such runs at the shutdown check, or A-20 reads "makes no shutdown write that changes the job".
- **REQ-191, A-18, INV-128:** consistent with today's behaviour (the refused end logs INV-128's stale-completion warning, 2034).
- **redis REQ-521 and SCN-510's note:** hold, now proved end to end.

### For the owner

- **Today's handling of a detached run's end** (findings, nothing changed):
  1. `RecordAsync` tries a lease-lost run's failed end again every PollInterval while the node's lease reckoning, counted from the last renewal that answered, has time left.
  2. `FailAsync` follows a refused retry or timeout with `MarkJobCancelledAsync`, so a detached run's failure can make two end calls.
  3. The shutdown check takes a lease-lost run whose handler still runs and sends a release, then a cancel, both refused, logged as `JobReleaseRefused` (A-20 above).
  4. A refused detached end logs `JobCompletionRefused` (2034, Warning) after `HandlerLostLease` (2089) already warned; its failure still counts in `bellhop.jobs.failed`, the duration histogram and the health failure rate.
- **2089's text** (and docs/event-ids.md) says that whatever the lease-lost handler "returns or throws is ignored". On Redis its end can be kept as a minimal record; elsewhere it is refused. Worth a wording fix.
- **The stale-end race stays open:** when a flush erases B's live re-claim too, A's stale end writes the minimal record; B's renewal is refused and B is detached, so its handler runs on against a finished job. Ways out are ST-061's (a live run's re-creation replacing a minimal record written under an older claim number while flagged; or `outcome` refusing when the run's lease had passed before the reset, losing SCN-510's outcome in that window).
- **A kept failure is DeadLettered while the core logs a scheduled retry** (ST-061's item, unchanged).

### Where to look hardest

- `tests/Bellhop.Redis.Tests/ResetRecoveryScenarioTests.cs`, the SCN-510 host test: real time, a 2 s lease, waits on the reconciliation's end and the server's clock passing the remembered lease end. Watch it in the gate.
- `src/Bellhop.Storage.Conformance/Checks/ClaimRaceChecks.cs`, the per-round check on PostgreSQL and SQL Server, whose `ExpireLeaseAsync` moves stored times across rounds; SQL Server first runs in the gate.
- `RunOutcomeRecordTests`' race pin: it asserts an outcome the owner may want changed.
