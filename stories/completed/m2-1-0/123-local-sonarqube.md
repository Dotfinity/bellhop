# ST-123 — Run a SonarQube analysis locally, with unit test coverage

**Milestone:** M2 · **Epic:** m2-1-0 · **Priority:** could · **Depends on:** — · **Kind:** chore

## Context

The owner wanted a SonarQube view of the code base (bugs, code smells, vulnerabilities, security hotspots, duplication and test coverage) and a report of it, repeatable from the repository. The build has no coverage tooling, and ST-113 left SonarAnalyzer.CSharp out of the build for its licence, so the analysis runs against a local SonarQube Community server in Docker and the Sonar rules apply only during that run.

## Acceptance criteria

- `bash eng/sonar.sh` starts or reuses a local SonarQube server, builds the solution under the scanner, runs the unit tests with coverage, uploads the analysis and waits for the server to process it.
- A first run against a new server needs no setup: it replaces the default admin password and caches a token; a second run reuses both.
- The run writes `sonar-report.md` (untracked): quality gate, measures, open issues by quality, severity, rule, file and project, every reliability and security issue, the hotspots to review and coverage by project.
- Coverage comes from an OSI-licensed tool, is off in every other test run, and adds no dependency to any package under `src/`.
- A server that doesn't come up, a failed scan or a failed background task fails the run with a message saying where to look; a failing unit test is reported but doesn't stop the analysis.

## Notes

Status: done (2026-12-12).

- Coverage: `coverlet.MTP` 10.1.1 (MIT), the Microsoft.Testing.Platform extension of coverlet, referenced by the unit test projects only. Chosen over Microsoft.Testing.Extensions.CodeCoverage, which is under Microsoft's own licence, the concern that kept Sonar's analyzer out in ST-113. It collects only when a run passes `--coverlet`; each project writes a timestamped `coverage.opencover.*.xml` under `artifacts/test/`, so the script deletes old ones first.
- Scanner: `dotnet-sonarscanner`, installed by the script into `artifacts/tools` (no tool manifest). Server: `sonarqube:community` as container `bellhop-sonarqube`, published on 127.0.0.1:12900 only (a port above 12000, away from the common ones), data in Docker volumes; the Elasticsearch bootstrap checks are off because Docker Desktop doesn't set `vm.max_map_count`.
- Credentials: `SONAR_ADMIN_PASSWORD` if set, otherwise a generated password kept in `artifacts/sonar/admin-password`; the token is cached in `artifacts/sonar/token`. Both are under the ignored `artifacts/`.
- The report is a .NET file-based app, `eng/sonar-report.cs`, so the repo gains no Python or jq dependency. It asks the server which metrics it has, because standard and multi-quality modes name them differently.
- Analysis scope: `sonar.inclusions=src/**`, so main code is `src/` only; the test projects come in as test code through MSBuild. Without it the scanner indexed 43,500 files, the worktrees under `.claude/` among them, and its JavaScript analyzer ran out of memory. Coverage is the unit tests on net10.0 and net11.0; the integration and e2e tests are not measured.
- Choices made during the first runs, each with a comment in the script:
  - The scan's build passes `-p:NuGetAudit=false`. The gate audits dependencies; a new advisory (CVE-2026-128145 on Microsoft.Bcl.Cryptography 10.0.15, published 2026-12-10, which fails the gate's restore) shouldn't stop a code analysis.
  - `ScheduleTimeZoneTests.CoreAssembly_NeverReadsTheMachinesLocalZoneOrClock` is left out of the coverage run: it scans the core's IL for clock reads, and coverlet's instrumentation adds `DateTime.UtcNow` calls.
  - A failing unit test prints a warning instead of stopping the run: an untracked Markdown file in a working tree fails the docs tests, and the gate is what holds the tests green.
  - `sonar.scm.disabled=true`: the scanner's JGit reported a blob missing that git reads through its multi-pack index. Blame only adds authors and new-code dates.
  - The token is a user token, not a global analysis token, which can't read security hotspots.
  - Scanner arguments use `-k:`/`-d:`, since Git Bash rewrites `/k:` as a path.
- `sonar-report.md` is in the docs tests' list of files that aren't pages, like `research.md`.
