# ST-114 — Split the test projects by kind

**Milestone:** M2 · **Epic:** m2-1-0 · **Priority:** should · **Depends on:** — · **Kind:** chore

## Context

Test projects were cut by package. Each one mixed tests of a type on its own with tests that start hosts, open sockets or talk to Docker, and some also mixed in browser or process runs. `Bellhop.Tests` held 71 unit classes beside 226 integration classes. `Bellhop.Dashboard.Tests` ran Playwright, TestServer and plain type tests together. So a quick loop always paid for the slow tests, and CI couldn't run the kinds apart. On 2026-12-05 the owner asked for the kinds to be split, and chose:

- every project is split;
- one folder per kind, holding `<Area>.<Kind>.Tests` projects;
- classes that run the in-memory conformance suite count as integration;
- CI runs each kind in its own job, and the gate takes a kind.

## Acceptance criteria

- `tests/unit/` holds tests of a type or the in-memory store: no host, socket, container or process.
- `tests/integration/` holds hosted tests and the stores' tests against real servers.
- `tests/e2e/` holds browser, packed-package, build-tool, separate-process and acceptance tests.
- `tests/support/` holds the projects that aren't tests.
- No test is lost or duplicated: the full list of test names across the solution is unchanged.
- The unit projects build and run without Docker.
- CI's build job runs unit and integration, and a separate e2e job runs e2e on the packed packages. `eng/gate.sh --kind` runs one kind, and with no kind the gate runs everything.
- CLAUDE.md, CONTRIBUTING, the docs and the scripts name the new paths.

## Notes

Status: done (2026-12-06)

### Decisions

- **Namespaces unchanged.** Every new project keeps its area's old root namespace (`Bellhop.Tests`, `Bellhop.Redis.Tests`, …). No file's namespace changed, and `--filter-namespace` still selects what it did. A test that names its own assembly changed (`StaticStateScanTests`, `OptionReferenceTests`).
- **History kept with the largest part.** Each split kept its directory and history in its largest part, and the smaller parts were `git mv`'d out of it. Shared helpers stay in the project that uses them most; the others link them, as before. A shared test-helper library could replace the links later, but it wasn't part of this story.
- **Helpers split so unit tests stay free of hosts and containers.**
  - `StoreReads` holds the store reads that used to sit in `WorkerTesting`.
  - `RecurringTesting.Nodes.cs` holds the node pass, as a partial of `RecurringTesting`.
  - Redis's `RecordingRules.ForStore` and `RecordingRules.ApplicationSuffix` replace `RedisTestScope.Rules` and `RedisTestScope.ApplicationSuffix`, so the Redis unit tests don't compile `RedisServer`, whose assembly fixture starts a container.
  - Unit-bound tests use `ConformanceTime.Start` instead of `JobNode.Start`; they are the same instant.
- **Departures from the first classification:**
  - `ConcurrencyLimitTests` stays in integration. Its child process only re-runs one of its own in-process tests with one processor, so the core has no e2e project.
  - The dashboard's auth contract classes stay together in integration, including those that test a type on its own. `AuthContractTests` compares each of them, compiled and in source, with the release baseline. It now also looks for the baseline's sources under the folder the tests had before the split (`tests/Bellhop.Dashboard.Tests`).
  - The PostgreSQL CPU and memory measurements, which start the measured node, moved to `Bellhop.PostgreSql.E2E.Tests` with the measured node's reference.
- **Samples left as they are.** They show users how to lay out their own tests. `eng/test-kind.sh integration` runs `samples/Bellhop.Samples.Tests`, which the whole-solution run used to cover.
- **Acceptance store suites renamed.** The suites take the new integration assembly names (`Bellhop.Redis.Integration.Tests`, …), because the packages show the stores' internals to those names. They are only built against this build's packages, so no older package is affected.
- **Choosing a kind.** `eng/test-kind.sh` builds a solution filter from the kind's folder, so a new project can't be left out. It fails when a test project sits outside the kind folders. The CI e2e job downloads the build job's packages with `gh`, as release.yml does, because `actions/download-artifact` is not among the pinned actions.

- **CI runs only the unit tests automatically** (owner, 2026-12-06, after the split). A push, pull request, merge group or the weekly schedule runs the build and the unit tests. The integration step and the store, samples, e2e, acceptance and compatibility jobs run only on a manual run of the CI workflow, whose `integration`, `e2e`, `acceptance` and `compatibility` checkboxes pick them. The release workflow still asks only for a successful CI run on the tagged commit, which a unit-only push run satisfies, so its comment asks for a manual run with the slow kinds before tagging.

### Verification

- The test list (`-list tests` on every test assembly) matched the 7,226 baseline names after each move commit.
- The solution builds with warnings as errors.
- `bash eng/test-kind.sh unit` passed, with the Redis and PostgreSQL unit projects run with Docker unreachable.
- The integration and e2e kinds were not run in full: the moves were checked by build and test list, following the owner's rule for move-only work.
- The auth-contract change compiles, but its baseline comparison is skipped today (1.0.0 is a new major after the 0.1.0 baseline), so it is unproven until a same-major baseline exists.
- The new e2e CI job runs only on a push.
