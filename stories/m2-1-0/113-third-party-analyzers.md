# ST-113 — Add third-party code analyzers

**Milestone:** M2 · **Epic:** m2-1-0 · **Priority:** should · **Depends on:** — · **Kind:** chore

## Context

The build runs the SDK's analyzers at `10.0-recommended`, enforces code style and treats warnings as errors. The owner wants stricter checks from NuGet analyzers, and on 2026-12-05 chose four packages: Microsoft.VisualStudio.Threading.Analyzers, Meziantou.Analyzer, Roslynator.Analyzers and SonarAnalyzer.CSharp. Existing findings are fixed, not baselined. A rule that doesn't fit the code base is turned off in `.editorconfig`, with a reason.

## Acceptance criteria

- Each package is referenced once, in the root `Directory.Build.props`, with `PrivateAssets="all"`, and its version and license are in `Directory.Packages.props`. No package gains a dependency.
- Each package's default warnings fail the build. Its info rules stay IDE hints.
- Every rule turned off in `.editorconfig` has a one-line reason. A rule that duplicates an SDK rule already gating is turned off in favour of the SDK rule.
- No public API changes. A rule whose only fix would change one is turned off where it applies.
- A `#pragma` suppression covers one deliberate case and states why.
- The build, the package checks and the gate pass.

## Notes

Status: in progress
