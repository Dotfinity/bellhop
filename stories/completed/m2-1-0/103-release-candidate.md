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

Status: done (2026-12-04)

### Decisions

1. **What the notices cover.** The bundle was read unminified (a scratch `vite build --minify false` outside the tree). `app.js` holds react, react-dom, scheduler, @radix-ui/react-slot, @radix-ui/react-compose-refs, clsx, tailwind-merge and class-variance-authority, and nothing else but rolldown's module runtime helpers (`__commonJSMin`, `__toESM`). `index.css` is Tailwind CSS's output (its base styles carry the `tailwindcss v4.3.5 | MIT License` banner). So `THIRD-PARTY-NOTICES.txt` covers those eight packages, tailwindcss and rolldown (with rolldown's THIRD-PARTY-LICENSE, rollup and esbuild, as its package ships it), and the copied shadcn/ui and Magic UI components. Only Bellhop.Dashboard packs it: no other package carries third-party code (a search of `src/` for copied or derived code found none).
2. **Where the licence texts come from.** Each package's own LICENSE file in `ui/node_modules`, installed with `npm ci --ignore-scripts` from the lockfile, copied verbatim; nothing was fetched from the web and no dependency changed. shadcn/ui's MIT text ("Copyright (c) 2023 shadcn") is the LICENSE.md of the `shadcn` npm package, published from the shadcn-ui/ui repository, of which two identical copies exist on this machine outside the repository. **Magic UI:** no copy of its licence exists locally, and the copied `shine-border.tsx` carries no copyright line, so the entry is the standard MIT text with "Copyright (c) Magic UI". The owner should check it against magicuidesign/magicui's LICENSE before 1.0.0.
3. **The notices check.** An entry is a heading line `name version (licence)` above the licence text. The Dashboard test walks package.json's dependencies through package-lock.json as Node resolves them (nested `node_modules` first), following dependencies, required peers and installed optional dependencies, never development dependencies; it adds tailwindcss and rolldown at their locked versions without following what those tools run on. A missing entry, or one at another version or licence, fails it, so a dependabot bump cannot ship without its notice. An entry for a package no longer bundled is not refused.
4. **The release workflow's gates.** It publishes only when the tag is `v` plus the version `dotnet msbuild -getProperty:Version` evaluates from the committed props, the commit is on main, and a ci.yml run on the commit succeeded: the release job itself runs only the package checks (Packaging.Tests on the packed packages) and the Docs release checks, and nuget.org versions cannot be deleted. The release notes are the changelog entry of the VersionPrefix (1.0.0-rc.1 takes `## [1.0.0]`), with its relative links pointed at the tag.
5. **Permissions and actions.** Top-level `permissions: {}`; build `contents: read` and `actions: read` (to find the CI run); publish `actions: read` only, in the `nuget` environment, and the only job that sees NUGET_API_KEY, running no repository code; the GitHub release job `contents: write` and `actions: read`. The actions are checkout, setup-dotnet and upload-artifact at the SHAs ci.yml pins. download-artifact is not pinned there, so the later jobs download with `gh run download`; the release is made with `gh release create --verify-tag`, or `gh release edit` on a rerun. Packages go up with `--skip-duplicate`, the `.nupkg` files with `--no-symbols` first and then the `.snupkg` files, so a rerun after a partial push still sends the symbols.
6. **Version and baseline.** 1.0.0-rc.1, with `BellhopReleaseBaseline` left at 0a74904c (0.1.0). As ST-076 designed, every compatibility comparison now skips across the 0 to 1 step (the OptionKeys baseline test reports the skip), so nothing compares rc.1 with 1.0.0; the comparisons resume once the baseline moves to v1.0.0.
7. **research.md** links `requirements.md` at 763de6fa, the last commit of main that has it, rather than dropping the reference: its section references (§4.15, ADR-3) read against that version.
8. **Analyzer help links** use the deprecations' form, `docs/diagnostics.md#<ID>`, and the page's rows carry `<a id="BELLHOP00N">` anchors.
9. **Wording.** The README and the packages' readme say 1.0.0 follows with no code changes unless the candidate turns up a defect, and do not claim the package is on nuget.org. SECURITY.md: only the latest version gets security fixes, rc.1 until 1.0.0, then the latest 1.x.

### Verified

- `ReleaseBaselineTests` 14/14; Docs `ReleaseChecks` 68 passed, 1 skipped (the cross-major OptionKeys comparison, decision 6); `SnippetSyncTests` and `DocSnippetsTests` 71/71.
- `ShippedPackagesTests` 23/23 with the new packaging test; `ThirdPartyNoticesTests` 13/13; `HelpLinkTests` and all of Analyzers.Tests 64/64; `DeprecationRulesTests` 17/17.
- Each spec-model script, run with RUN_TLC unset, stops with exit 1 and a message naming it; no path under the owner's home directory remains outside the stories.
- release.yml: no workflow linter is installed locally (no actionlint), so it was checked by reading, a YAML parse, and running its tag/version evaluation (`1.0.0-rc.1`) and its awk/sed note extraction on the real changelog (42 lines; the two relative links rewritten to the tag; a version with no entry fails). Not verifiable before a real run: `gh run download` of an artifact of the same, still running, workflow run, and nuget.org's answer to a duplicate `.snupkg`.
- Every commit builds in Release (`git rebase main --exec`).
- Code review (dotnet-code-reviewer, main...HEAD): one must-fix, these Notes; the should-fix findings were fixed in 1f3b7fa4, 0f2e2767 and 12901ec6. Left: a fourth private copy of the find-Bellhop.slnx loop in HelpLinkTests, which follows the per-project pattern. The reviewer wrote a memory note under `.claude/agent-memory/` in the main checkout.
- `/security-review` of main...HEAD: no findings.
- Gate: `bash eng/gate.sh` at 12901ec6 on main d7879bda (`artifacts/gate-final.log`): 14,511 tests, 14,400 passed, 2 failed, 109 skipped. Both failures are outside the story and recorded in `stories/bugs-to-fix.md` (ad51e8d2): PostgreSQL `ClaimCostTests.ClaimingAndCompletingAJob_With60000JobsEnqueued_ReadsAsManyBuffersAsWith2000` (the unthrottled claim read 54 buffers at 2,000 jobs and 70 at 60,000), which passed alone straight after, 3/3; and RedisNotifications `SqlServerApiKeyConformanceTests.RevokesRacingAnExpire_…`, the known deadlock in `TestDatabase.DisposeAsync`'s drop after the test's checks, not rerun alone as SQL Server tests run only inside a gate. Every test this story added or touched passed in it.

### The owner's release checklist

In order. "Owner" steps only the owner can do; Claude does the push steps only after the owner confirms.

1. **Owner:** on nuget.org, check that the ids `Bellhop`, `Bellhop.Dashboard`, `Bellhop.EntityFrameworkCore`, `Bellhop.PostgreSql`, `Bellhop.Redis`, `Bellhop.SqlServer`, `Bellhop.Sqlite`, `Bellhop.Storage.Conformance` and `Bellhop.Testing` are free, and reserve the `Bellhop` ID prefix.
2. **Owner:** create an API key scoped to push `Bellhop*`, then the GitHub environment `nuget` with required reviewers, and the secret `NUGET_API_KEY` in it. Before any tag is pushed: a workflow that names a missing environment creates it with no protection.
3. **Owner:** enable private vulnerability reporting, which SECURITY.md sends reporters to.
4. **Owner:** delete the remote branch `origin/req-v2`.
5. **Owner:** make the repository public. The history then shows its single author email and the Co-Authored-By lines of every commit; stories, specs and CLAUDE.md are published as they are.
6. **Claude, after the owner confirms:** push only main (`git push origin main`), wait for its CI run to pass (release.yml refuses a commit without one), then create the tag on that commit and push only it (`git tag v1.0.0-rc.1 <commit>`, `git push origin v1.0.0-rc.1`). Never `--tags` or `--all`: the local tag `old-main` carries 10–43 MB TLC dumps, and there are 82 local branches.
7. **Owner:** approve the `nuget` environment's run. The workflow pushes the nine packages and their symbols and creates the GitHub pre-release.
8. **Later, 1.0.0** (a follow-up story once rc.1 has soaked): date the CHANGELOG entry; move the rules from `AnalyzerReleases.Unshipped.md` to Shipped; drop `VersionSuffix`; drop the `--prerelease` flags (README.md, src/PACKAGE.md, docs/getting-started.md, production.md, redis.md, testing.md, store-conformance.md, samples/README.md) and the rc.1 wording in README.md's status and install lines, src/PACKAGE.md and SECURITY.md's supported versions; release as in step 6 and 7 with the tag `v1.0.0`; then point `BellhopReleaseBaseline` at `v1.0.0`. The owner also checks Magic UI's copyright line (decision 2).

### Where to look hardest

- `.github/workflows/release.yml`: it has never run. The same-run artifact download, the CI-run lookup and the environment approval are the parts only a real tag exercises.
- `ThirdPartyNotices`'s closure walk and the Magic UI entry.
- The rc.1 to 1.0.0 step is covered by no compatibility comparison (decision 6).
