# ST-129 — Trim redundantly defensive meta tests

**Milestone:** M2 · **Epic:** m2-1-0 · **Priority:** could · **Depends on:** — · **Kind:** refactor

## Context

A review of the meta tests (package, convention, docs and release checks), done with the owner one check at a time on
2026-12-19, found checks that defend against what something else already enforces, or that defend twice. The owner
set three rules for what stays:

1. No test only re-checks a value that central config sets once (`src/Directory.Build.props`, `BannedSymbols.txt`,
   `Directory.Packages.props`): changing that value is a visible edit, which review catches.
2. No test only proves that a package is absent, unless including it would break a build. A requirement that only
   says "don't use library X" is removed; a requirement that says more gets a note.
3. A checker's own test stays only if the bug it guards would make the real check pass silently. Happy paths,
   message-wording pins and edge cases where a bug fails loudly go. The compatibility checkers (schema, OpenAPI,
   Redis key layout, deprecations) are left as they are.

A requirement that loses its only test gets "Not enforced by a test (decided by the owner on 2026-12-19)" in its spec,
as TECH-89 has.

## Acceptance criteria

- Explicit enum values under `src/` are enforced by Roslynator's RCS1161 as an error; `EnumRulesTests` is gone.
- The package checks no longer re-check target frameworks, the licence, the single version, package ids or the
  BannedApiAnalyzer reference; TECH-2 carries the note.
- No test only proves a dependency is absent, unless including it would break a build. TECH-9 and TECH-36 are
  removed from the specs and the trace; TECH-8 carries the note. The core dependency audit is gone.
- The StackExchange.Redis floor is explained beside its version in `Directory.Packages.props`; TECH-52 carries the
  note. `DependencyAudit` is gone.
- The `tools/` exemption for a dotnet tool package that does not exist is gone; ST-086 names the current frameworks.
- `TimeSourceRulesTests` keeps the runtime scan, the real-API check and the misspelled-id theory.
- The docs checkers' own tests (option reference, snippets, getting started, option keys) keep one row for each way
  the real check could pass silently, in one theory each where they share a shape.
- The changelog and upgrade-guide checks are gone. The release workflow refuses a release whose changelog entry is
  undated. NFR-23 and NFR-22 carry notes.
- `ReleaseBaselineTests` keeps its real check and one refused row for each branch. Package validation's silencing
  check is one fact: no `CompatibilitySuppressions.xml` under `src/`.
- `StaticStateScanTests` keeps every row of mutable state and drops the rows of immutable state.
- Every requirement whose tests were touched still has a tagged test or carries a note; NFR-4 carries one for its
  "no ASP.NET Core package" measure.
- Build, tests and the gate pass.

## Notes

Status: done (2026-12-19). The gate passed but for two tests this story does not touch, which passed rerun alone (below).

- Checked before relying on them: RCS1161 errors on a partly implicit enum (JobState with one value removed). SYSLIB1006
  does **not** fail the build when two `BellhopLog` events share an id (built with 1001 changed to 1000). The owner
  kept `LogCatalogueTests` for that reason, though `EventIdCatalogueTests` also catches a clash across every package:
  it gives the clash in the fast loop of `Bellhop.Unit.Tests`.
- A library that depends on the xunit.v3 runner fails its own build ("xUnit.net v3 test projects must be executable"),
  so Bellhop.Testing or the conformance package can never ship it; the assertions that they don't were dropped.
- TECH-36 ("plain ADO.NET, without EF Core or Dapper") is a don't-use-an-ORM rule in positive wording, and no test
  proved it: its trait sat on tests of the SQL stores' shared helpers (`StoreJsonTests`, `StoreRowsTests`,
  `SqlStoreIdsTests`), which now carry TECH-37, TECH-40 and TECH-42, the stores that use them. The owner removed it,
  with `PostgreSqlAssembly_ReferencesNpgsql`, which re-checked a project reference. TECH-9 was removed; TECH-8 implies it.
- `DependencyAudit`'s restored-graph reader was still used by the acceptance runs, so it moved to
  `tests/e2e/Bellhop.Acceptance.E2E.Tests/TestSupport/RestoredDependencies.cs` without the author lookup; the packaging
  e2e tests link it.
- `HostCompatibilityTests` (acceptance) no longer checks that the worker and console apps resolve no ASP.NET Core
  package, though that is part of NFR-4's measure: the owner applied the exclusion rule to it too, and NFR-4 carries
  the note. It still checks the apps resolve the packed Bellhop packages; `RestoredDependencies` stopped collecting
  framework references, which nothing read any more.
- The gate failed on two tests this story does not touch: the SQL Server container crashed starting on net10.0 (the
  known kind, ST-101), and `BlockedJobTests` timed out once on net11.0 under load. Both passed rerun alone; the
  second is recorded in `stories/bugs-to-fix.md`.
- `EventIdCatalogueTests`' comparison self-test was dropped rather than reworded: the comparison reports no difference
  only for identical text, so the test could only pin wording.
- Release workflow: the changelog step now also refuses a release (no pre-release suffix) whose entry is undated;
  checked locally against today's `## [1.0.0] - Unreleased` (refused for 1.0.0, accepted for 1.0.0-rc.1).
- Left as they were, by decision: the compatibility checkers (schema, OpenAPI, Redis key layout, deprecations) and the
  repository and package-list helpers. `EveryProjectUnderSrc_IsPacked` stays: it alone catches a `src/` project
  missing from `Bellhop.slnx`, which the release would otherwise not ship.
