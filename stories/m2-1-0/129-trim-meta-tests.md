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
- No test only proves a dependency is absent. TECH-9 and TECH-36 are removed from the specs and the trace; TECH-8
  carries the note. The core dependency audit is gone.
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
- Every requirement whose tests were touched still has a tagged test or carries a note.
- Build, tests and the gate pass.

## Notes
