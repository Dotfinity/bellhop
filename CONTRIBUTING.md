# Contributing to Bellhop

Thank you for helping. This page covers the terms your contribution is accepted under and the checks it has to pass.

## Licence of contributions

Contributions are accepted under the project's licence, MIT. There is no Contributor Licence Agreement (CLA) to sign, and the project will never ask for one. See [GOVERNANCE.md](GOVERNANCE.md).

## Before you open a pull request

Run the gate. It is the same sequence CI runs:

```bash
bash eng/gate.sh
```

It restores with the NuGet vulnerability audit, builds for net10.0 with warnings as errors and trim analysis on the core, packs every package, and runs every test, including the package checks over the packed output.

CI runs only the unit tests on a pull request. A maintainer runs the integration, e2e, acceptance and compatibility tests on demand, from a manual run of the CI workflow that ticks the kinds it needs, so run the gate locally before you ask for a review.

The tests are split by kind: `tests/unit` needs nothing but the SDK, `tests/integration` starts hosts and needs Docker for the database and Redis servers, and `tests/e2e` drives a browser (an installed Chrome or Edge), the packed packages and separate processes. While you work, run the kind that covers your change, for example `bash eng/test-kind.sh unit`; `bash eng/gate.sh --kind unit` does the same after the gate's build and pack.

For a SonarQube view of the code, `bash eng/sonar.sh` starts a local SonarQube server in Docker, analyses the solution with the unit tests' coverage and writes a summary to `sonar-report.md`; the full analysis is at http://localhost:12900. The first run sets the server's admin password to `SONAR_ADMIN_PASSWORD`, or to a generated one it keeps in `artifacts/sonar/admin-password`.

Every package under `src/` is a first-party package, and the gate holds each one to these rules:

- It targets net10.0 and nothing else: no .NET Framework, and no framework that is out of support.
- Its id is `Bellhop` or `Bellhop.<Area>`, and its public types are in the `Bellhop` namespace or under it.
- It declares the MIT licence and has the same version as every other first-party package. It depends on other first-party packages at exactly that version.
- It does not depend on a distributed-lock library. Coordination lives in the job store.
- The core package `Bellhop` depends only on the BCL and `Microsoft.Extensions.*`, never on ASP.NET Core or Entity Framework Core, and builds without trim warnings.

## Changing the dashboard's front end

The dashboard's pages are a React app in `src/Bellhop.Dashboard/ui`, built with Vite, Tailwind CSS, shadcn/ui and Magic UI. The shadcn/ui and Magic UI components are copied into `ui/src/components`, never referenced as packages. The built files in `ui/dist` are committed and embedded in the package, so the .NET build and the gate need no Node.js. After you change anything under `ui/`, rebuild with Node.js 20.19 or later and commit `ui/dist` and `ui/dist.sha256` with the change:

```bash
cd src/Bellhop.Dashboard/ui
npm ci
npm run build
```

The gate fails while `ui/dist.sha256` does not match the sources. Pin every npm package to an exact version, with a permissive licence. The package ships `THIRD-PARTY-NOTICES.txt`, which holds the licence of everything the build puts into `ui/dist` and of every component copied into the source: a package whose code the build puts into `ui/dist` (the runtime dependencies and theirs, Tailwind CSS and rolldown) needs its entry at the installed version, a heading `name version (licence)` with the licence text from its package, and the gate fails until it has one. Only the free, MIT-licensed Magic UI components may be used, never Magic UI Pro. Pages load nothing from another origin, use only relative URLs, and run no inline script.

## Releasing

A maintainer releases by pushing the tag `v<version>`, for the version `src/Directory.Build.props` declares, on a commit of main whose CI run has passed; a release (no suffix) first dates its entry in `CHANGELOG.md`. `.github/workflows/release.yml` then builds, checks and packs the packages on GitHub Actions, pushes them to nuget.org with trusted publishing (a short-lived key exchanged for the run's OIDC token, so no API key is stored) once a reviewer of the `nuget` environment approves, and creates the GitHub release from the changelog entry, as a pre-release when the version has a suffix. Packages are never published from a workstation: only a CI build keeps local paths out of the symbols.

## Issues

Issues are triaged on a best-effort basis. Please don't report security problems in issues; follow [SECURITY.md](SECURITY.md).
