# ST-115 — Target .NET 11 alongside .NET 10

**Milestone:** M2 · **Epic:** m2-1-0 · **Priority:** should · **Depends on:** — · **Kind:** chore

## Context

Every package targeted only `net10.0`. .NET 11 shipped in November 2026, and TECH-1 still said ".NET 8 and .NET 10" although .NET 8 reached end of support on 2026-11-10 (flagged in ST-041's Notes). On 2026-12-06 the owner chose to add a `net11.0` target to every package, not only to test on .NET 11, and amended TECH-1 to ".NET 10 (LTS) and .NET 11".

## Acceptance criteria

- Every first-party package ships `lib/net10.0` and `lib/net11.0`, and the package checks fail a package that lacks either.
- The core package carries its analyzers once, in `analyzers/dotnet/cs`.
- Trim analysis is clean for both targets.
- The unit and integration tests run on both runtimes.
- A `net11.0` consumer application restores, builds and runs against the packed packages.
- CI and the release workflow install both SDKs.
- TECH-1, the README, the docs and CLAUDE.md name .NET 10 and .NET 11.

## Notes

Status: done (2026-12-06)

### Decisions

- **Built with the .NET 11 SDK.** `global.json` asks for 11.0.100, which builds both targets. `AnalysisLevel` stays pinned at `10.0-recommended`, so the new SDK adds no analyzer rules in this change. The workflows install the .NET 10 SDK too, for the runtime the net10.0 tests and e2e apps need.
- **One dependency floor for both targets.** Microsoft.Extensions.*, EF Core, Npgsql and the rest keep their 10.0.x versions for `net11.0` too, so an application on either runtime can use them and NuGet lifts them in a .NET 11 application. A version split by target waits until we want an API that only .NET 11 has.
- **Analyzers packed once.** The core's pack hook now runs only for `net10.0`, because the analyzers' package path is the same for every target and a second copy fails the pack.
- **Which tests run on both runtimes.** The unit and integration tests multi-target. The e2e tests stay on `net10.0`, since their apps and process paths are built for it. The core consumer test in `Bellhop.Packaging.E2E.Tests` runs once per target against the packed packages.
- **Startup validation on .NET 11.** .NET 11 marks `IStartupValidator` obsolete (SYSLIB0066) and the host calls `IAsyncStartupValidator`. The tests that ran validation by hand now go through `HostingTesting.ValidateOnStartAsync`, which uses the contract the host on that runtime calls. The packages themselves don't touch either interface.
- **.NET 11 sets the W3C random trace flag.** A job enqueued on .NET 11 stores a traceparent ending in `-03` instead of `-01`. Bellhop stores whatever flags the runtime gives, and `ActivityContext.TryParse` reads any flags, so a .NET 10 node of a mixed cluster still reads it. A `TraceContextTextTests` row proves that on both runtimes. The tracing tests now compare against the span's own `Id` rather than a hand-built `-01` string.
- **.NET 11's System.Text.Json source generator keeps an init-only property's initializer** when the payload lacks the property, as reflection already did. Required properties still get their default. Jobs that use a source-generated context therefore read old payloads slightly differently on the two runtimes. `PayloadVersionToleranceTests` pins down both behaviours.
- **The trace pin for TECH-1 is stale.** ST-001's pin in `stories/trace.json` hashes the old wording. `stories.py check` will report the drift until the pins are refreshed with the refiner tooling, which this repository doesn't carry.
- **.NET Standard is not added.** .NET Framework stops at .NET Standard 2.0, so 2.1 reaches nothing beyond .NET Core 3.x (out of support), Mono and Unity, and every supported .NET already runs `net10.0`. A 2.0 target would be a .NET Framework port that the Dashboard (ASP.NET Core) and the EF Core package cannot join, against TECH-2. The analyzers stay on `netstandard2.0` because the compiler needs that, not as a package target.

### Verification

- The solution builds for both targets with warnings as errors and trim analysis on.
- The full gate ran once: every failure on .NET 11 is covered by the decisions above. The packaging tests that read one dependency per package now check each target's group. The store tests that failed under the gate's load (throttle races, claim cost, promotion, notification wait, memory footprint, a Redis-notifications batch history time) passed when re-run on their own, on both runtimes. Most of them are already in `bugs-to-fix.md`.
- After the fixes: `eng/gate.sh --kind unit` passed, the telemetry, options-validation, payload-tolerance and trace-context tests passed on both runtimes, and `Bellhop.Packaging.E2E.Tests` passed, including the `net11.0` consumer application. The full gate was not run again, because the fixes after it changed only tests.
