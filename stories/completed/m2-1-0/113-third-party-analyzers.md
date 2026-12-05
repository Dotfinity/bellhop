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

Status: done (2026-12-05)

- **Three packages, not four.** SonarAnalyzer.CSharp is under the Sonar Source-Available License v1.0, not an OSI license. The owner chose to leave it out on 2026-12-05. A trial build found about 1,500 findings in about 40 rules and took the full build from about 38 s to 51 s. Versions: Microsoft.VisualStudio.Threading.Analyzers 18.12.1 (MIT), Meziantou.Analyzer 3.0.344 (MIT), Roslynator.Analyzers 5.0.1 (Apache-2.0).
- **Severity.** Each package's default warnings gate. Roslynator's many info rules stay IDE hints, so it adds few gating checks. Raising one of them is a later choice, rule by rule.
- **Findings when added.** Threading: about 680 (379 Async-suffix names, 125 awaits on foreign tasks, 102 sync calls in async methods, 65 sync waits). Meziantou: about 9,000, of which 7,270 were ConfigureAwait (MA0004), 619 string `==` (MA0006), 415 string comparers (MA0002) and 248 file names in tests (MA0048). Roslynator: 71, of which 60 were summaries on internal members.
- **Fixed rather than turned off.** Private helpers renamed with the Async suffix. Deliberate fire-and-forget calls marked with `_ =`. Nine `object` gates became `System.Threading.Lock` (none uses `Monitor`). In tests: inner exceptions kept, `TimeZoneInfo` compared with `Equals`, `HasFlag` replacing `& ... != 0`, a property test's message now names the key holder (it printed the type name), a shadowed local renamed, `UseShellExecute = false` made explicit.
- **Suppressed in place (each with a reason).** Five sync `Dispose` bridges over async disposal (VSTHRD002). Inner exceptions left out on purpose because the message would show a password, a connection string or stored data (MA0054: five in `src`, four in tests). Four empty catch-alls that already said why (RCS1075). The metrics helpers that only forward a `TagList` (RCS1242). Two test fixtures.
- **Turned off, with the reason in `.editorconfig`.** JoinableTaskFactory rules (VSTHRD003, VSTHRD011). VSTHRD103, because it was buffered-row `IsDBNull` reads and SQLite's synchronous-underneath calls. A null `Task?` (VSTHRD114, MA0022, RCS1210). Duplicates of gating SDK rules: MA0004/CA2007, MA0015/CA2208, MA0027/CA2200, RCS1194/CA1032. Ordinal-by-default string equality (MA0002, MA0006). Struct layout (MA0008). Folder-named types (MA0049). Method length (MA0051). Internal summaries (RCS1139). Scoped: test names and conformance test names (VSTHRD200), `IJobEvents`' public `On*` hooks (VSTHRD200), tests' deliberate blocking, fixtures, regexes and collections, and the docs snippets' layout (MA0047, MA0048).
- **No public API change.** Every rename is private, and every rule whose fix would touch public API is turned off where it applies.
- **Verification.** A probe file with an `async void`, an `object` lock and an empty catch-all failed the build on VSTHRD100, MA0158 and RCS1075. Each commit builds clean with warnings as errors. The gate ran once at the end: 14,603 tests, 3 failed and 175 skipped. The three failures were `GarnetDetectionTests`, whose fixture could not start its Docker container because the port was already allocated. Re-run alone, all three passed.
