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

Status: not started.
