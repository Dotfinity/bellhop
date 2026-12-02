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

## Acceptance criteria

- Once the handler of a run detached for a lost lease finishes, the node makes exactly one end call for that run, matching how the handler ended (succeed, fail or cancel), with the run's own lease token. A release at shutdown is not sent. The node does not retry the call if it fails or is refused.
- A refused or failed end call for a detached run changes nothing:
  - it fires no job event;
  - it counts no metric for that end;
  - it adds no history entry;
  - it logs at most one line at Debug.
- On every store, a stale token is refused and leaves the job exactly as another node's claim or the recovery left it. A conformance check in `Bellhop.Storage.Conformance` proves this for every store that runs the suite.
- On Redis, SCN-510 holds in full. A run whose lease expired during the reconciliation without re-asserting has its outcome recorded as REQ-521's minimal record when its handler finishes. ST-061's "For the owner" item is closed, and its test of the partial behaviour is replaced.
- The jobs specs' detachment wording (REQ-191 and the lease-lost rules, findings A-18 and A-20) is checked against the new behaviour. Any change needed is listed in the Notes for the owner to make with refiner-requirements; this story does not edit the specs.
- Shutdown, draining and abandonment on timeout behave as before. Their existing tests stay green.

## Notes

Status: not started

- From ST-061's review: a stale run's end call can write the terminal record ahead of a live re-claim of the same job, and this story's end call makes that likelier. The acceptance criteria above require a stale token to be refused. Check that the Redis minimal record is written only when the job's record is missing, never over a re-claimed job, and test that race.
- Files to start from: `src/Bellhop/Execution/ClaimLoop.cs` (`LostLeaseAsync`, `RecordDetachmentAsync`), the run's end paths, and ST-061's run memory in `src/Bellhop.Redis`.
