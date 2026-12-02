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

Status: in progress

### What was built

No production code changed. Three tests:

- **SCN-510 end to end:** `ResetRecoveryScenarioTests.Scn510_ARunWhoseLeaseExpiredDuringTheReconciliationWithoutReasserting_KeepsItsOutcome_WhenItsDetachedHandlerEnds` (a success and a failure row). How it runs:
  - a worker host runs j1 on a hooked connection, then a FLUSHALL;
  - the hook makes every call that names j1's hash fail before it is sent, until the reconciliation has ended (`StoreReconciled`, store Ready) and j1's remembered lease has passed by the server's clock;
  - once the hook lifts, the next renewal is refused (`LeaseRenewalRefused`), and the core logs `HandlerLostLease` while the handler still runs;
  - on release, the end call writes the minimal record: Succeeded, or DeadLettered for the failure; one history entry, reason `RecreatedAfterReset`, the host's node; 4325 once, after 2089; the run forgotten; no `JobCompletionRefused`.
  - It replaces `RunOutcomeRecordTests.Scn510_…WhenItsHandlerEndsBeforeItsNextRenewal`, which called the store directly and carried the wrong comment that the core never ends a detached run.
- **Conformance, every store:** `ClaimConformance.OnceAnotherNodeReclaimedAJob_EveryEndUnderTheOldTokenIsRefused_AndLeavesTheReclaimsRecordAsItWas`.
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
