# ST-135 — Move duplicated store tests into the conformance suite

**Milestone:** M2 · **Epic:** m2-1-0 · **Priority:** should · **Depends on:** ST-133 · **Kind:** refactor

## Context

Occurrence decisions, stopped occurrences, last outcomes and job counts are tested by hand on PostgreSQL and in memory
only. In the conformance suite every store runs them. Databases differ, so a store must be able to state its difference
rather than fail falsely.

## Acceptance criteria

- The shared cases are conformance suites that all five stores run; no case is lost.
- Differences of precision or clock are traits of `ConformanceStore`. A store's class can override a test, with a comment
  saying why, and add tests of its own.
- An overridden test is shown to run once with its traits.
- A failure on another store is a bug to fix, unless the difference is shown to be the engine's.

## Notes
