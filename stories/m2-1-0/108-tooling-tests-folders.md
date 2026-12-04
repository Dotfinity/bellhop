# ST-108 — Give the packaging, acceptance and testing-package tests feature folders

**Milestone:** M2 · **Epic:** m2-1-0 · **Priority:** must · **Depends on:** ST-103 · **Kind:** refactor

## Context

See ST-106 for the owner's 2026-12-05 decision. `tests/Bellhop.Packaging.Tests` has 32 files at its root, and other projects link several of them. `tests/Bellhop.Testing.Tests` has 15. `tests/Bellhop.Acceptance.Tests` has 12 at its root and a folder named after a milestone (`M2/`, with `Apps/M2`, `M2Cluster` and `M2Node`), which means nothing to someone reading the public repository.

## Acceptance criteria

- `tests/Bellhop.Packaging.Tests` has these folders, each its own namespace:
  - `Packages/`: nuspec, package info, package rules, shipped packages, consumer apps
  - `PublicApi/`: public type reader, release baseline, package validation silencing, enum rules
  - `Deprecation/`, `Dependencies/`, `Schema/`
  - `TestSupport/`: Repository, PackedPackages and other shared helpers

  Every project that links one of these files (`Include="..\Bellhop.Packaging.Tests\…"`) points at its new path.
- `tests/Bellhop.Acceptance.Tests`'s root tests move into `Compatibility/` (API, host, mixed version, upgrade), `Resilience/` (clock skew, node killed, simultaneous start, store down at startup) and `Setup/` (minimal setup, getting started, conformance from packages, dashboard run).
- A separate commit renames the M2 suite: `M2/` → `Scenarios/`, `Apps/M2` → `Apps/Scenarios`, `M2Cluster` → `ScenarioCluster`, `M2Node` → `ScenarioNode`, and their docs and comments. It renames the app project only if nothing outside the test project names it. Trait values (`Req`) don't change.
- `tests/Bellhop.Testing.Tests` has `Inline/` for the inline-execution tests and `TestSupport/` for its helpers.
- `.github/workflows` and `eng/*.sh` name no moved namespace or class, or are updated.
- No behaviour changes. Each move shows as a rename. The moved projects' tests and the gate pass.

## Notes

Status: not started
