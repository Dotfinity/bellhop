# ST-128 — Simplification review, tier 2: conformance kit helpers

**Milestone:** M2 · **Epic:** m2-1-0 · **Priority:** could · **Depends on:** ST-124 · **Kind:** refactor

## Context

Tier 2 of the simplification review (2026-12-08, not committed; tier 1 was ST-124). The conformance checks repeat the
same failure constant, five claim-by-id helpers and four copies of the "end the claimed run in state X" switch. They
move into one internal helper class. The review's conformance-build-4 (one wiring file per store) was declined by the
owner: it would need an exception to the one-type-per-file rule.

## Acceptance criteria

- One internal `ConformanceJobs` in `src/Bellhop.Storage.Conformance/Checks/` holds the shared `Failure`, `ClaimByIdAsync` and `EndRunAsync`; `ContinuationStore.Failure` and `EvaluationStore.Failure` alias it.
- The copies in the checks and in `MemoryJobs` use it; node names stay as each check asserts them.
- The conformance package's public API is unchanged. Build, tests and the gate pass.

## Notes

Status: done (2026-12-13).

- `ConformanceJobs` holds `Failure`, `ClaimByIdAsync(store, id, node, lease)` and `EndRunAsync(store, claimed, state, node, parameters)`. `EndRunAsync` takes the claim rather than an id and a token: every caller has the claim, and it carries both.
- `Failure` replaces the nine private copies in the checks. `ContinuationStore.Failure` and `EvaluationStore.Failure` alias it, as their `using static` readers need. `MemoryJobs.Failure` is removed rather than aliased: its three readers (`JobCountsStoreTests`, `NamespaceClaimRaceTests`, `DashboardNamespaceTests`) now use `ConformanceJobs.Failure`.
- `ClaimByIdAsync` now backs `ContinuationStore.ClaimAsync`, `EvaluationStore.ClaimAsync`, `QueryJobsChecks.ClaimAsync`, `RecurringHistoryStoreChecks.ClaimAsync` and the claim in `QueryStore.CreateAsync`. They stay as one-line wrappers that pass their own node and lease ("runner", "node-a", the evaluation's long lease), so their callers don't change.
- Narrowed: `ClaimByIdThrottleStoreChecks.ClaimByIdAsync` stays. It returns the whole `JobClaimById` because its checks expect refusals, so the must-claim helper doesn't fit it.
- `EndRunAsync` replaces the four end-the-run switches (QueryStore, ContinuationStore, TagSummaryStoreChecks, MemoryJobs). Each caller still passes its own node. The assertion messages of the claim and the end step now read the same everywhere. No check or test asserts on those messages.
- Not done, as the review left them optional: the shared `Ct` (with no project-wide static using it saves nothing), and the per-view creation, Unroutable and Awaiting branches, which differ.
- Only internal members changed, so the package's public API is the same.
- `ConformanceJobsTests` (unit, TECH-105) cover the claim, each state the end step reaches with its node and parameters, and the step failing on a job that isn't enqueued, a lease that has ended, and a state no run ends in.
- Gate: 3 failures out of 28,840, none in code this story touches: `ChannelOutboundRulesTests` (Teams 307 redirect, net10.0), PostgreSQL `ThrottleRaceTests` (sliding window, a known flake), and SQL Server `TaggedJobsRaceTests` (an execution timeout in the test database's disposal). Each class passed when rerun on its own.
