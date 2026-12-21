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

Status: done (2026-12-21); the full gate runs once, after ST-135.

- **Deprecations.** `docs/diagnostics.md` keeps the rule for deprecating an API (an id from BELLHOP900 to BELLHOP999, a
  link and a table row), but nothing checks it now. `ApiCompatExcludedAttributes.txt` still leaves `[Obsolete]` out of
  the API comparison, so a changed id or link is not caught there either. NFR-21 lost its only tests and has the note.
- **Auth.** No auth test class changed. What is lost: a removed or renamed auth test, or a removed `InlineData` row, no
  longer fails a check. NFR-20 keeps its other tests (API, schema, Redis keys, option keys, JSON API) and says that
  auth behaviour is not compared with the last release.
- **Sample.** The `UseStore` factory records `store created` and returns an `InMemoryJobStore` on the application's
  `TimeProvider`. No coverage is lost: the two tool tests compare the whole record, so a created store fails them, and
  no store call can happen before the store is created. The recorded calls were never asserted.
- The links to `ReleaseBaseline.cs` in the packaging e2e and dashboard integration projects went with their only users.
- `trace.json` is unchanged: no requirement was removed, and ST-129 left the pins alone when it added such notes.
- Verified: the solution builds with no warnings; `BuildToolingTests` 3 of 3; `OpenApiCompatibilityTests`, the packaging
  `PublicApi` tests, `DashboardAccessTests` and `DashboardRoleAndClaimTests` pass on net10.0 and net11.0 (one
  `OpenApiCompatibilityTests` case skips on each). The packaging e2e project was built, not run.
