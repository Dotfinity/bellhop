# ST-118 — A docs site at bellhop.dotfinity.eu

**Milestone:** M2 · **Epic:** m2-1-0 · **Priority:** should · **Depends on:** — · **Kind:** docs

## Context

The documentation lives as Markdown in `docs/` and reads well on GitHub, but there is no site to link from the package pages, search across, or browse with a sidebar. On 2026-12-06 the owner asked for a static site built with Zensical, the successor to Material for MkDocs, published on Cloudflare under `bellhop.dotfinity.eu`.

## Acceptance criteria

- `zensical build --clean --strict` builds the site from `docs/` with no warnings; a broken link fails it.
- The site has every page of `docs/README.md` in its sidebar, C# highlighting, search, and light and dark themes; the snippet projects under `docs/snippets/` are not published.
- Links from `docs/` to files outside it work on both GitHub and the site.
- `.github/workflows/docs.yml` builds the site strictly on every change to the docs; Cloudflare Workers Builds, connected to the repository, deploys it from `main` with `wrangler.jsonc` and gives each pull request a preview.
- `https://bellhop.dotfinity.eu` serves the site.
- The docs tests pass.

## Notes

Status: in progress: the code is in; the Cloudflare project and its domain are the owner's to set up.

### Decisions

- **Zensical, not docfx or Material for MkDocs.** Material is being retired in favour of Zensical by the same authors, and it reads the pages as they are. docfx would add an API reference from the XML comments, which nobody has asked for yet; it can be added beside the guides later.
- **Pinned to 0.1.5.** Zensical is young; `eng/docs-requirements.txt` pins it so a release cannot break the build, and a bump is a deliberate change. It sits outside `docs/` because Zensical publishes every non-Markdown file there; `docs/Directory.Build.props` is excluded for the same reason.
- **Links out of `docs/` are GitHub URLs.** The changelog, the samples and the tests that pages cite are not on the site; relative links to them would break there and fail the strict build. Absolute `github.com/Dotfinity/bellhop/blob/main/...` links work in both places.
- **Cloudflare builds from the repository, as a Worker with static assets.** The owner connected the repository in Cloudflare (2026-12-06), so GitHub holds no Cloudflare token and each pull request gets a preview. Cloudflare now sets new projects up as Workers rather than Pages; `wrangler.jsonc` names `site/` as the assets and serves Zensical's `404.html` for a missing page. The GitHub workflow only builds, so a broken link shows on the pull request too.

- **Readers are sent to the site; source stays on GitHub.** Once the site was live (2026-12-07), the packages' project URL, the package readme's documentation links, the analyzers' help links (`/diagnostics/#BELLHOP00n`) and the Bellhop skill point at `bellhop.dotfinity.eu`. The repository URL, licence, security policy, changelog and samples stay GitHub links. The help-link tests derive the diagnostics page from `PackageProjectUrl`, so the two cannot drift. 1.0.0-rc.1's analyzers still link to GitHub, which keeps working.

### Owner setup

1. Cloudflare → Workers & Pages → Create → import `Dotfinity/bellhop`, project name `bellhop`.
2. Build command `pip install -r eng/docs-requirements.txt && zensical build --clean --strict`; deploy command `npx wrangler deploy`; preview builds on.
3. Advanced settings → build variable `PYTHON_VERSION` = `3.13`; build watch paths `docs/**`, `zensical.toml`, `eng/docs-requirements.txt`, `wrangler.jsonc`.
4. After the first deploy: the Worker → Settings → Domains & Routes → add custom domain `bellhop.dotfinity.eu` (`dotfinity.eu` must be a zone in the same account).
