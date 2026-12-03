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

Status: not started
