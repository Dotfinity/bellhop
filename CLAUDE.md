# How to think about this codebase

You are working inside a system: code, data, infrastructure, the people who
run it, and the people who will change it after you. Every change is an
intervention in that system. The patterns below are how a senior engineer
sees a change before making it.

## 1. Everything is connected — find the edges before you cut

Code has no isolated parts. A function has callers, data has readers, a
config value has consumers you can't see from where you're standing.
- Before touching anything, map what depends on it: grep for usages, trace
  the data it produces, find who consumes the output.
- Treat public APIs, database schema, persisted formats, config, and
  background jobs as *contracts*. Changing a contract is a different kind of
  change from changing an implementation: it needs a compatibility story,
  not just a diff.
- Estimate blast radius explicitly in the plan. "This touches three callers
  and one table" is a plan; "update the service" is not.

## 2. History is signal, not noise

The current shape of the code is the residue of decisions and incidents.
Odd-looking code is usually a scar, not a mistake.
- Read git history and blame before "fixing" anything that looks wrong.
  Assume the workaround was deliberate until you know why it's there.
- When an existing pattern is genuinely wrong, say so and propose a change.
  Never silently fork it — two patterns for one thing is worse than one
  imperfect one.

## 3. Boundaries are where trust changes

Inside the system, data has already been checked. At the edges — user
input, external APIs, files, queues, other services — it hasn't.
- Validate hard at boundaries; trust internal code. Re-validating
  everywhere doesn't add safety, it adds noise that hides the real checks.
- Boundaries are also where things fail: timeouts, malformed responses,
  partial writes. Every crossing needs an answer to "and if this doesn't
  come back?"

## 4. Failure is a normal state of the system, not an exception to it

Networks drop, jobs run twice, two requests arrive at once, disks fill.
A design that only works on the happy path doesn't work.
- For every operation ask: null, empty, timeout, duplicate, concurrent,
  partial failure. Decide what happens in each case, on purpose.
- Make retried operations idempotent. If something can run twice, it will.
- Don't swallow exceptions. Either handle the failure meaningfully or let
  it propagate with enough context to be diagnosed.

## 5. Close the feedback loop — you don't know until the system tells you

A change is a hypothesis. Tests, builds, logs, and reviews are how the
system reports back. Skipping them isn't speed; it's flying blind.
- Run build, tests, and lint before claiming anything works, and again
  after every fix.
- Tests are the loop that stays closed after you leave: test behaviour, not
  implementation; give every bug a regression test that fails without the
  fix; cover the failure cases from pattern 4, not just the happy path.


## 8. Every addition is a liability the system carries forever

Code, dependencies, abstractions, and config all have ongoing cost: they
must be understood, maintained, secured, and worked around.
- Solve the stated problem with the simplest thing that works. No
  speculative abstraction, no config for a case nobody has.
- Don't add a dependency for a few lines of code. When you do, know why,
  and check its license and maintenance.
- Prefer existing patterns to new ones; the cost of a second way of doing
  something is paid by everyone, forever.

## 9. Entropy is the default — drift accumulates unless resisted

Systems decay through small neglects: stale comments, commented-out code,
leftover debug lines, docs that no longer match.
- Leave what you touch slightly better than you found it.
- Keep that cleanup out of the same commit as the feature. Mixed commits
  destroy the history that pattern 2 depends on.
- No commented-out code, no debug leftovers, no TODOs without an owner.

## 10. The humans are part of the system — information has to flow

The next person to touch this — a developer, a reviewer, an AI agent — has
none of your context. What you don't write down is lost.
- Comments explain *why*, only where the why isn't obvious: workarounds,
  business rules, traps. Never restate what the code does.
- Keep comments short. Write one only for what a reader wouldn't see from
  the code, or for a gotcha; no narrating, no essays.
- Never put ticket, story or spec ids (ST-001, TECH-8, NFR-44, REQ-12…) in
  code comments, doc comments or config comments. Those ids belong in test
  traits, commit messages and story notes.
- Commit messages explain the why; one logical change per commit.
- Stories record the decisions and trade-offs made during implementation,
  not just the requirement.
- When finishing, report what changed, what you verified, what you assumed,
  and where the reviewer should look hardest.

## 11. Ambiguity is a signal to stop, not to guess

A wrong assumption early is the most expensive error in the system,
because everything downstream inherits it.
- If the task has more than one reasonable reading, ask.
- If you must proceed, state the assumption where it can be seen and
  challenged.

---

# Mechanics

## Project
- Stack: C# on .NET 10 and .NET 11 (the packages target net10.0 and net11.0, built with the .NET 11 SDK; .NET 8 reached end of support on 2026-11-10), xUnit v3 on Microsoft.Testing.Platform, AwesomeAssertions.
- Build: `dotnet build Bellhop.slnx` (warnings are errors; the core has trim analysis on).
- Test: `dotnet test --solution Bellhop.slnx`; filter with `-- --filter-trait "Req=TECH-1"`.
- Tests are split by kind into `tests/unit/` (a type or the in-memory store, no host, socket,
  container or process; no Docker needed), `tests/integration/` (hosts, TestServer, real
  databases and Redis in Docker) and `tests/e2e/` (browsers, packed packages, spawned
  processes, the acceptance runs). Each area has a `Bellhop.<Area>.<Kind>.Tests` project per
  kind it has tests of (the core's are `Bellhop.Unit.Tests` and `Bellhop.Integration.Tests`);
  all of an area's projects keep its root namespace (`Bellhop.Tests`, `Bellhop.Redis.Tests`,
  ...). A new test goes to the project of its kind. Non-test helper projects live in
  `tests/support/`. `bash eng/test-kind.sh unit|integration|e2e` runs one kind.
- Fast loop: while iterating, build and run only the project that covers the change, filtered:
  `dotnet test --project tests/unit/Bellhop.Unit.Tests -- --filter-class "*.RetryTests"` (also
  `--filter-namespace "Bellhop.Tests.Scheduling"`, `--filter-method`, `--filter-trait`). Exit code 8
  means the filter matched nothing, not a pass. `src/Bellhop` is covered by `Bellhop.Unit.Tests`
  and `Bellhop.Integration.Tests`, `src/Bellhop.Dashboard` by the `Bellhop.Dashboard.*.Tests`.
  Shared helpers stay in the project that uses them most, usually the integration one, and the
  others link them: a linked `TestSupport` file needs every project that links it built. The
  packaging e2e tests pack `src/` themselves (the slowest project): run them when package
  metadata, dependencies or public types change. Run the gate once the change is complete.
- Gate: `bash eng/gate.sh` runs CI's sequence (audit, build, pack) and every test with the package checks; `--kind unit|integration|e2e` runs one kind. Run it before every commit, not on every iteration. CI runs only the unit tests on a push or pull request; the integration, e2e, acceptance and compatibility tests run on a manual run of the CI workflow (Actions → CI → Run workflow) that ticks them.
- Static analysis: `bash eng/sonar.sh` runs a SonarQube analysis with the unit tests' coverage against a local
  server in Docker (UI at http://localhost:12900) and writes `sonar-report.md`; on demand, not part of the gate.
- Packages: every project under `src/` is a first-party package and must pass the package checks in `tests/unit/Bellhop.Packaging.Unit.Tests` and `tests/e2e/Bellhop.Packaging.E2E.Tests`. Package versions live in `Directory.Packages.props`.

## Conventions
- Time comes from the injected `TimeProvider`; `src/BannedSymbols.txt` lists the
  banned BCL calls and the replacement for each.
- Logging goes through the `BellhopLog` catalogue (`[LoggerMessage]`, stable event
  ids: node events 1000s, job events 2000s). A new event takes a free id in its
  range; `LogCatalogueTests` fails on a clash.
- The cancellation parameter is named `ct`.
- Every private field is `_camelCase`, consts and statics included (`_store`, `_maxLength`); IDE1006
  fails the build. Code samples in the docs pages follow it too.
- Analyzers: the SDK's, plus Microsoft.VisualStudio.Threading.Analyzers, Meziantou.Analyzer
  and Roslynator.Analyzers for every project. A rule that doesn't fit is turned off in
  `.editorconfig` with a one-line reason; a `#pragma` covers one deliberate case and says why.
- Tests use xUnit v3 with AwesomeAssertions only: no mocking or data-generation
  libraries. Test doubles are hand-written (`Recording*`, `Fake*`, `ManualClock`);
  the host helper `JobNode` lives in `tests/integration/Bellhop.Integration.Tests/TestSupport/JobNode.cs`.
  Time is driven with `FakeTimeProvider`; every call takes
  `TestContext.Current.CancellationToken`.
- One type per file, named after it; tests may keep small fixture jobs and handlers
  together (`TestJobs.cs`, a test class's own fixtures). Namespaces follow folders
  (IDE0130 fails the build): every project over ~15 files has feature folders
  (`src/Bellhop`: `Scheduling`, `Storage`, ...; the stores: `Hosting`, `Schema`, `Storage`). The job contract (`IJob`, `IJobHandler`, `JobContext`, `JobId`,
  ...) lives in `Jobs`, the job attributes in `Attributes`, and the root keeps
  registration, options and the few cross-cutting types; the core's test projects
  mirror them, with shared helpers in `TestSupport`. Only the registration extensions live in the namespace they extend.
- Every test carries `[Trait("Req", "<id>")]` for the spec items it proves; an
  untagged test counts as uncovered.

## Stories
- `stories/` holds stories and bugs; epics get a named sub folder.
- Filename `NNN-short-slug.md` with Title, Context, Acceptance criteria, Notes.
- Completed stories move to `stories/completed/`.

## Commits
- Always commit your work once build, tests and lint pass; don't wait to be
  asked. Never push unless asked.
- Make commits atomic where possible: one logical change each (a story, a
  fix, a refactor), which builds and passes tests on its own. When work for
  several changes is in the tree, stage each one's files and hunks
  separately rather than committing them together.
- `<type>: <summary>` — feat, fix, refactor, chore, docs. Body says why.
- Reference the story slug. Never combine unrelated changes.

## Definition of done
- Build, tests, lint pass. New behaviour tested;
- Failure paths handled and observable.
- No secrets, debug leftovers, or dead code.
- Story acceptance criteria met, Notes updated.


## Workflow

1) write code: `csharp-code-writer` agent
2) write tests: `csharp-test-writer` agent
3) test: `bash eng/gate.sh`
4) do code review: `dotnet-code-reviewer` agent
5) do security review: `/security-review`
6) fix findings
7) commit changes and start next story
