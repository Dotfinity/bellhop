# ST-131 — Remove tests that guard nothing

**Milestone:** M2 · **Epic:** m2-1-0 · **Priority:** could · **Depends on:** — · **Kind:** refactor

## Context

Nothing in `src/` is deprecated, yet a reader, rules and fixtures check deprecations. `AuthContract` checks that other
tests still exist, not what they prove. The build tooling sample writes out all of `IJobStore` to record one line. The
owner chose to remove them on 2026-12-21, which reverses ST-129's decision to leave the deprecation checker.

## Acceptance criteria

- The deprecation checks and `AuthContract` with its tests are gone; every dashboard auth test stays.
- The sample records `store created` around an `InMemoryJobStore`.
- Requirements that lose their only test carry the "Not enforced by a test" note.

## Notes
