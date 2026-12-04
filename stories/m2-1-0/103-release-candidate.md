# ST-103 — Prepare 1.0.0-rc.1 for the public release

**Milestone:** M2 · **Epic:** m2-1-0 · **Priority:** must · **Depends on:** ST-076 · **Kind:** release

## Context

The owner decided on 2026-12-04 to wrap up M2 and make the first public release: the GitHub repository goes public and the packages go to nuget.org. The first published version is **1.0.0-rc.1**, followed by 1.0.0 with no code changes; the compatibility promises ST-076 built start at 1.0.0. The repository is published as it is, stories, specs and CLAUDE.md included. M3 pauses until 1.0.0 is out.

A read-only audit of main at 7ce8bcd8 (2026-12-04) found no secrets in tracked files or in the history. It found what this story fixes:

- **Bundled code without its notices.** `src/Bellhop.Dashboard/ui/dist/assets/app.js` bundles React, react-dom, scheduler, @radix-ui/react-slot and compose-refs, clsx and tailwind-merge (MIT) and class-variance-authority (Apache-2.0); the build strips their licence comments. CONTRIBUTING.md:29 says shadcn/ui and Magic UI components (MIT) are copied into the source. The Bellhop.Dashboard package redistributes all of it with no notice.
- **No publish workflow.** `.github/workflows/ci.yml` runs on pushes to main, pull requests, a schedule and dispatch only. A local `dotnet pack` embeds local source paths in the PDBs, because `ContinuousIntegrationBuild` is set only on GitHub Actions (`Directory.Build.props:18-20`), so packages must be built in CI.
- **Preview wording that a release contradicts:** README.md:5 ("Nothing is released yet") and the future-tense headings at :7 and :17; `src/PACKAGE.md`:5, the readme of all nine packages ("This is a preview of the M1 core"); SECURITY.md:19 ("Until 1.0, only the latest preview..."). The README has no install step.
- **Scripts that default to the owner's machine:** `specs/model/{dashboard,jobs,recurring}/run_all.sh`, `specs/model/{integrations,redis}/run_all.py` and `specs/model/hosting/run_checks.py` default to a path under the owner's home directory.
- **A broken link:** research.md:5 links to `requirements.md`, which no longer exists.
- **Smaller gaps:** no npm entry in `.github/dependabot.yml` for `src/Bellhop.Dashboard/ui`; the analyzer descriptors (`src/Bellhop.Analyzers/BellhopDiagnostics.cs`) have no `helpLinkUri`; CHANGELOG.md has no link definitions for its versions.

What the release checks from ST-076 expect for a pre-release, per the audit: `VersionPrefix` 1.0.0 with `VersionSuffix` rc.1 is accepted against the undated `## [1.0.0] - Unreleased` entry, and `BellhopReleaseBaseline` stays at 0a74904c (0.1.0) until 1.0.0 is tagged.

## Acceptance criteria

- `src/Directory.Build.props` sets the version to 1.0.0-rc.1. `BellhopReleaseBaseline` is unchanged. CHANGELOG.md keeps its undated 1.0.0 entry and gains link definitions for its versions. The analyzer rules stay in `AnalyzerReleases.Unshipped.md` until 1.0.0.
- A `THIRD-PARTY-NOTICES.txt` at the root carries the licence of every third-party component bundled into or copied into a package: the dashboard bundle's runtime dependencies, with their licence texts as their own packages ship them, and the copied shadcn/ui and Magic UI components. Bellhop.Dashboard packs it. A packaging test fails when the package lacks it, and a test fails when a runtime dependency in the dashboard UI's `package.json` has no entry in it.
- `.github/workflows/release.yml` publishes on a pushed `v*` tag, pre-release tags included:
  - it runs in a GitHub environment named `nuget`, so the owner can require approval;
  - it checks out with full history and fails unless the tag equals `v` plus the version the committed props declare;
  - it builds and packs in Release on GitHub Actions, so `ContinuousIntegrationBuild` applies, and pushes every `.nupkg` and `.snupkg` to nuget.org with the `NUGET_API_KEY` secret, skipping duplicates so a rerun is safe;
  - it creates the GitHub release from the version's CHANGELOG entry, marked as a pre-release when the version has a suffix;
  - its permissions are the least each job needs, and its actions are pinned by SHA as in `ci.yml`.
- The README, `src/PACKAGE.md` and SECURITY.md describe a released library at 1.0.0-rc.1: what it does in the present tense, an install step (`dotnet add package Bellhop --prerelease` plus a store package) above the quick start, and which versions get security fixes. The docs' `--prerelease` install flags stay while the version is a pre-release.
- The spec-model scripts take the TLC runner's path from an environment variable and fail with a message naming it when it is unset; nothing defaults to a path on one machine.
- research.md has no broken link; dependabot covers the dashboard UI's npm packages; each analyzer descriptor has a `helpLinkUri` to the place its rule is documented.
- The Notes hold the owner's release checklist, in order, with what Claude does after the owner confirms and what only the owner can do.
- The gate passes.

## Out of scope

- Publishing to nuget.org, changing the repository's visibility and its settings: the owner's.
- 1.0.0 itself: dating the CHANGELOG entry, moving the analyzer rules to Shipped, dropping the `--prerelease` flags, and moving `BellhopReleaseBaseline` to the v1.0.0 tag afterwards. That is a follow-up once rc.1 has soaked.
- A package icon, a code of conduct, issue and pull request templates, and per-package readmes: the owner's call.
- Rewriting git history.

## Notes

Status: not started
