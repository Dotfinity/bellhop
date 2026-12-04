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

Status: done (2026-12-05)

### Layout

- `src/Bellhop.Dashboard` (78 files): root 2 (DashboardLog, StoreUnavailableException), Actions 4, Endpoints 21, Hosting 1, JobLinks 4, Launches 4, Security 22, Streaming 5, Views 15. `ui/`, `openapi.json` and the csproj, with its embedded resource LogicalNames, are untouched.
- `tests/Bellhop.Dashboard.Tests` (118 flat files moved, Browser unchanged): root 4 (EnumValuesTests, ThirdPartyNoticesTests and its ThirdPartyNotices and LockedPackage), Actions 1, Endpoints 23, Hosting 4, JobLinks 1, Launches 6, Network 4, Security 28, Streaming 5, TestSupport 32, Views 10, Browser 33.
- The test project imports `Bellhop.Dashboard.Tests.TestSupport` with a `<Using>` item, as Bellhop.Tests does its own. The `src` namespaces are per-file usings, as in Bellhop.Tests.
- One commit for src and tests together: the tests do not build against a moved src without their usings, so neither half builds alone.

### Judgement calls

- **DashboardApiKeys → Security**, not Endpoints. It is an endpoint group (list, create, revoke) like DashboardTags, but the story puts API keys in Security, and its tests are the API key contract tests, which sit in Tests/Security.
- **DashboardSettings → Security.** It is what the start decided about access: policies, grants, API keys, basic auth, read-only.
- **DashboardEvents and DashboardJobEvents → Streaming**, not Endpoints. They are the two Server-Sent Events endpoints and do nothing but drive DashboardEventStream.
- **DashboardPermissionText and ApiKeyText → Security**, not Views: they belong to permissions and API keys.
- **OwnCheckAllowAnonymous and PasswordCheckSlots → Security** (endpoint protection, password checks).
- **Tests/Hosting**: DashboardStartupTests, DashboardNodeRegistrationTests, DashboardWithAlertsTests and NoWorkerDashboardTests are about mapping and registering the dashboard node. DashboardStartupTests stays an auth contract class.
- **Tests/Endpoints** also has IdleLoadTests, NoWorkerBannerTests, OverviewReadFaultTests (the overview), DashboardNamespaceTests and the OpenAPI comparison (OpenApiCompatibility and its tests).
- **Tests/Views** has the masking tests (DashboardSensitivePayloadTests, SensitivePayloadPropertyTests, DashboardUnmaskableTextTests, the three DashboardHttpJob*Tests).
- **Helpers beside their only user**, as Bellhop.Tests does: AuthContract (Security, for AuthContractTests), DashboardFilterIgnoringStore (Security, for DashboardApiKeyBindingTests), OpenApiCompatibility (Endpoints), ThirdPartyNotices and LockedPackage (root, for ThirdPartyNoticesTests), NetworkEvent, NetworkListeners and OutboundNetworkListener (Network). ActivityListeners is a collection definition shared by any test that listens, so it is in TestSupport. LaunchPayloads and LaunchScenarioJobs are in TestSupport because the browser and hosting tests use them too.
- **Shared samples left where they are.** DashboardAccessTests holds the endpoint samples (`SampleBodiesAsync`, `Classify`, `Performed`...) that the Actions, Endpoints, Hosting, Network and Views tests use, and DashboardStartupTests holds the RecordingStep that DashboardBasicAuthStartupTests uses. Those files now import `Bellhop.Dashboard.Tests.Security` or `.Hosting`. Moving the samples to TestSupport would change content, not only paths, so it is left for later.

### Changes beyond moves and usings

- **`JobLinks.JobLinks`.** The folder `JobLinks/` makes `Bellhop.Dashboard.JobLinks` a namespace that holds a type of the same name. Inside any other `Bellhop.Dashboard.*` namespace, `JobLinks` alone then names the namespace (CS0118), as the enclosing namespace's members are looked up before the file's usings. The two uses outside the folder (DashboardApi, DashboardJobs) write `JobLinks.JobLinks`. Renaming the type or the folder would avoid it, if the owner prefers.
- **AuthContractTests** read each contract class's source at `tests/Bellhop.Dashboard.Tests/<Name>.cs`, at the baseline and in the build. They now read the build's source from the folder its namespace names, and find the baseline's by file name in the root or any of the build's feature folders, so a class that changed folder since the baseline is still compared (the review's point: two fixed candidate paths would let a later folder change drop a class silently). Without it, ReadingTheSource fails now, and once the baseline moves past this story the baseline check would find no class and fail. The baseline checks skip while the baseline is 0.1.0 and the build 1.0.0, so they were run once with the skip disabled locally: 8 of 8 passed, each class found at the flat baseline.
- **The basic-auth start message and DashboardPasswordHash's doc** show `Console.WriteLine(Bellhop.Dashboard.Security.DashboardPasswordHash.Create(...))`. The docs snippet (`Operations/DashboardAccess.cs`) and its copy in `docs/production.md` changed with it, as the snippet no longer compiles otherwise and the docs tests compare the page with it. The rest of the docs is ST-112's.
- The docs snippets and the M2 acceptance app import `Bellhop.Dashboard.Security` for DashboardPermission; JobLinks.cs and LaunchEditors.cs drop `using Bellhop.Dashboard;`, which no longer holds anything they use.

### Public types (for ST-112's changelog)

| Old full name | New full name |
| --- | --- |
| `Bellhop.Dashboard.DashboardBasicAuthOptions` | `Bellhop.Dashboard.Security.DashboardBasicAuthOptions` |
| `Bellhop.Dashboard.DashboardBasicAuthUser` | `Bellhop.Dashboard.Security.DashboardBasicAuthUser` |
| `Bellhop.Dashboard.DashboardPasswordHash` | `Bellhop.Dashboard.Security.DashboardPasswordHash` |
| `Bellhop.Dashboard.DashboardPermission` | `Bellhop.Dashboard.Security.DashboardPermission` |
| `Bellhop.Dashboard.BellhopDashboardConventionBuilder` | `Bellhop.Dashboard.Endpoints.BellhopDashboardConventionBuilder` |
| `Microsoft.AspNetCore.Builder.BellhopDashboardEndpointRouteBuilderExtensions` | unchanged |

`Bellhop.Dashboard` itself now holds no public type, so an application that names DashboardPermission or the options needs `using Bellhop.Dashboard.Security;`. `MapBellhopDashboard` and the convention builder's methods still need no using.

**Logger categories:** none changed. The dashboard logs under the fixed category `"Bellhop.Dashboard"` (`MappedDashboard.LogCategory`), not a type's full name.

### Tests and runs

- `dotnet build Bellhop.slnx`, warnings as errors, after each step, docs snippets included.
- The added usings were checked once with IDE0005 raised to a warning and doc files generated for the tests (a local build only): none of the added `Bellhop.Dashboard.*` usings is unneeded after three were dropped, and no cref is unresolved.
- `dotnet test --project tests/Bellhop.Dashboard.Tests`: 1,672 tests, 1,669 passed, 3 skipped (the OpenAPI and auth contract baseline checks, which skip across a major version).
- **Gate** (`bash eng/gate.sh`, `artifacts/st106-gate.log`): 14,603 tests, 14,427 passed, 175 skipped, 1 failed. The failure was `Bellhop.Tests.Notifications.TeamsChannelTests.AHostileSubject_ReachesTeamsAsInertText_InTheOneTextRun`, a 30 s wait for the sender's attempt while other worktrees ran their gates; this story touches nothing it uses. Rerun alone, the class passed 2 of 2. Every project that links a moved file passed in the gate: PostgreSql, Redis, SqlServer and Sqlite (Docker was up), and the Acceptance tests, whose app runs skip without `BELLHOP_ACCEPTANCE=1`.
- **API compatibility.** No test failed on the public renames. The baseline (`0a74904c`) is 0.1.0 and the build 1.0.0, so the comparisons that would see them (`Acceptance.Tests.ApiCompatibilityTests.EveryPackageOfTheBuild_KeepsThePublicApiOfTheBaselinesPackage`, the OpenAPI and auth contract checks) skip across the major version; the API check also runs only in the acceptance run. Once the baseline moves to this commit or later, the new names are the baseline's, so nothing is expected to fail then either. The upgrade app names no dashboard type.

### For the owner

- **Public types outside the root namespace.** As the criteria ask, the five public types moved to `Bellhop.Dashboard.Security` and `Bellhop.Dashboard.Endpoints`, so `Bellhop.Dashboard` holds no public type. The core keeps its builder and options at the root (`Bellhop`). Keeping the dashboard's public types at its root instead would mean no public rename; rc.1 freezes whichever is chosen.
- **Left for ST-112:** CLAUDE.md's conventions still name only `src/Bellhop` and `tests/Bellhop.Tests` as having feature folders, and `docs/production.md` uses `DashboardPermission` without naming the using it needs.
