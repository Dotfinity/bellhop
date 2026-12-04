# ST-106 — Give the dashboard package and its tests feature folders

**Milestone:** M2 · **Epic:** m2-1-0 · **Priority:** must · **Depends on:** ST-103 · **Kind:** refactor

## Context

The repository goes public with 1.0.0-rc.1. `src/Bellhop` and `tests/Bellhop.Tests` already have feature folders (6945b12a, 7b3d229b, c9206fb6). `src/Bellhop.Dashboard` still has 78 files at its root, and `tests/Bellhop.Dashboard.Tests` has 118. The owner decided on 2026-12-05 to give every flat project feature folders before rc.1 is published, and to move public types too, so their public namespaces change. Nothing is published yet.

IDE0130 fails the build when a namespace doesn't match its folder. So each file moves and has its namespace changed in the same commit, as c9206fb6 did, and git still sees the moves as renames.

## Acceptance criteria

- `src/Bellhop.Dashboard` has these folders, each its own namespace:
  - `Hosting/`: BellhopDashboardEndpointRouteBuilderExtensions, still in `Microsoft.AspNetCore.Builder` with the IDE0130 pragma as in `src/Bellhop/Hosting/BellhopServiceCollectionExtensions.cs`.
  - `Security/`: basic auth, API keys, access rules, grants, permissions, password hashing and endpoint protection, including the public DashboardBasicAuthOptions, DashboardBasicAuthUser, DashboardPasswordHash and DashboardPermission.
  - `Endpoints/`: the API endpoint groups, the endpoint data source and its needs, assets, path, mapped dashboard, query, request body, responses and store reads, and the public BellhopDashboardConventionBuilder.
  - `Actions/`, `Launches/`, `Streaming/`: the event stream and job stream updates.
  - `Views/`: the \*Text formatters, \*Json, \*View, the job attempts, masking and the list request.
  - `JobLinks/`.
  - The root keeps only what every folder uses (DashboardLog, StoreUnavailableException). Record in the Notes any file whose folder was a judgement call.
- `ui/`, `openapi.json` and their embedded resource names are unchanged.
- `tests/Bellhop.Dashboard.Tests` mirrors those folders:
  - shared apps, APIs, checks, fakes and helpers go in `TestSupport/`;
  - the no-outbound-connection tests and their listeners go in `Network/`;
  - `Browser/` stays.
- Every `<Compile Include="..\Bellhop.Dashboard.Tests\…" Link=…>` in other projects points at the new path: the PostgreSql, Redis, SqlServer, Sqlite and Acceptance tests and any other linker. Their usings follow.
- No behaviour changes. Strings that hold a moved type's full name (assertions, logger categories) are updated, and the Notes list every public type's old and new full name for ST-112's changelog.
- `git log -M --stat` shows the moves as renames. The build passes, as do the Dashboard tests and every project that links a moved file. The gate passes.
- Moving public types fails the API compatibility check against `BellhopReleaseBaseline`, and possibly the upgrade test that builds on the baseline packages. Don't suppress that and don't move the baseline: the merge to main moves it in its own `build:` commit right after this story. Record the failing tests in the Notes. Every other test must pass.

## Notes

Status: not started
