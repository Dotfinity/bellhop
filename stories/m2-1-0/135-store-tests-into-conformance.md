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

### Where each case went

"Both" is a case that the PostgreSQL and the in-memory class each had. Every shared case runs on all five stores.

| Cases | Had it | Now |
|---|---|---|
| Occurrences: first occurrence, given instant, Skip and Queue against each earlier state, two recurring jobs, waiting ones in the way, queue maxima, start order, start limits, Allow, CancelPrevious (processing, enqueued or failed, several), superseding (4), argument checks | both | `OccurrenceConformance` |
| Occurrences: marked cancelled, brought back from Unroutable, skipped with no job, Queue2 (2), plain queue and Queue1 full (2), CancelPrevious on a finished job | memory | `OccurrenceConformance` |
| Occurrences of one name created from several nodes at once | PostgreSQL | `OccurrenceConformance` |
| An earlier job no longer stored | both | `OccurrenceConformance`; the unit test keeps the variant of a processing job, which no store member removes |
| Waiting starts from several nodes at once | PostgreSQL | already covered by `RecurringTriggerConformance` |
| A recurring job's maxima, by add and by replace (4 rows) | PostgreSQL | `RecurringDefinitionConformance` |
| One transaction (xmin), a decision waiting for a row lock, a return from Unroutable racing a decision, the manager's trigger now | PostgreSQL | stay in `OccurrenceStoreTests` of PostgreSQL |
| New occurrences that no store could decide are refused (8 rows) | memory | stays in the unit `OccurrenceStoreTests`: no store is involved |
| Stopped occurrences: all 9 PostgreSQL and all 12 in-memory cases | both, 3 in memory only | `StoppedOccurrenceConformance` |
| Last outcomes: all 8 PostgreSQL and all 10 in-memory cases; the delete and the removal are two checks | both, 2 in memory only | `LastOutcomeConformance` |
| Job counts: all but the one below; the window of the failed attempts is checked with that of the successes | both, 4 in memory only | `JobCountsConformance` |
| Job counts: a transition later than the store's time is out | both | stays in both `JobCountsStoreTests`: it needs a clock set back, which no store member does |

### A bug it found

On SQL Server an occurrence's start gave the jobs it cancelled or superseded a later time than its own job, because each
cancellation read the clock again. `IJobStore.CreateOccurrenceAsync` and `StartWaitingOccurrencesAsync` read the clock
once. The cancellation now takes the write's time. Seven cases of `OccurrenceConformance` failed without the fix.

### Overriding a test

A throwaway test showed that xUnit v3 runs an override once, with the suite's `[Fact]` or `[Theory]`, display name, data
rows and traits, without repeating any of them; a trait filter finds it. Repeating `[Fact]` or a trait is harmless.
Repeating a theory's data attributes runs each row twice. The remarks of `StoreConformance` and
`docs/store-conformance.md` say so. No store needs an override today, and no trait or hook was added.

### Decisions

- Only the four new suites have virtual tests. Making the older ones virtual can follow when a store needs it.
- Times are bounded by the store's time before and after the call, so a running clock passes. Occurrence ids are compared
  by order, as the contract promises no values.
- The edges of the job counts' window are moved by the window's length and judged by the time the read reports. They are
  exact on a fake or frozen clock, and looser on SQL Server and Redis, whose clocks run.
- The long history is 50 years old, not PostgreSQL's 100, as SQL Server's shift of the stored times is limited to an int
  of seconds.
- The races run the suite's 15 rounds, where PostgreSQL's had 10. The stop races keep the rounds they had: 20 on
  PostgreSQL, 200 in memory.
- The in-memory suites are in the integration project, beside the store's other conformance classes. CI runs only the
  unit tests on a push, so the in-memory cases of the table (63 test methods on main, 3 of them still unit tests) now run
  in the gate and in the manual integration run. The four classes need no host and no Docker, so they could move to
  `Bellhop.Unit.Tests` if they should run on every push: the owner's decision.
- The acceptance run's lower bound of suite cases was 409 while the suite had 498; it is now the real count, 623.
