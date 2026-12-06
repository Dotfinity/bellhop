# ST-118 — A docs site at bellhop.dotfinity.eu

**Milestone:** M2 · **Epic:** m2-1-0 · **Priority:** should · **Depends on:** — · **Kind:** docs

## Context

The documentation lives as Markdown in `docs/` and reads well on GitHub, but there is no site to link from the package pages, search across, or browse with a sidebar. On 2026-12-06 the owner asked for a static site built with Zensical, the successor to Material for MkDocs, published on Cloudflare Pages under `bellhop.dotfinity.eu`.

## Acceptance criteria

- `zensical build --clean --strict` builds the site from `docs/` with no warnings; a broken link fails it.
- The site has every page of `docs/README.md` in its sidebar, C# highlighting, search, and light and dark themes; the snippet projects under `docs/snippets/` are not published.
- Links from `docs/` to files outside it work on both GitHub and the site.
- `.github/workflows/docs.yml` builds the site on a pull request that touches the docs and deploys it to the Cloudflare Pages project `bellhop-docs` from `main`.
- `https://bellhop.dotfinity.eu` serves the site.
- The docs tests pass.

## Notes

Status: in progress: the code is in; the Cloudflare project, secrets and domain are the owner's to set up.

### Decisions

- **Zensical, not docfx or Material for MkDocs.** Material is being retired in favour of Zensical by the same authors, and it reads the pages as they are. docfx would add an API reference from the XML comments, which nobody has asked for yet; it can be added beside the guides later.
- **Pinned to 0.1.5.** Zensical is young; `eng/docs-requirements.txt` pins it so a release cannot break the build, and a bump is a deliberate change. It sits outside `docs/` because Zensical publishes every non-Markdown file there; `docs/Directory.Build.props` is excluded for the same reason.
- **Links out of `docs/` are GitHub URLs.** The changelog, the samples and the tests that pages cite are not on the site; relative links to them would break there and fail the strict build. Absolute `github.com/Dotfinity/bellhop/blob/main/...` links work in both places.
- **Deployed with Wrangler, not Cloudflare's Git integration.** The build runs in GitHub Actions with the same strict check a pull request gets, and only the built `site/` is uploaded; Cloudflare needs no access to the repository. The deploy job runs in a `docs` environment, where the secrets can be scoped.

### Owner setup

1. Cloudflare → Workers & Pages → create a Pages project `bellhop-docs` with Direct Upload.
2. Create an API token with Account → Cloudflare Pages → Edit; add it as `CLOUDFLARE_API_TOKEN`, and the account id as `CLOUDFLARE_ACCOUNT_ID`, to the repository or its `docs` environment.
3. Pages project → Custom domains → `bellhop.dotfinity.eu`. When `dotfinity.eu` is a Cloudflare zone the CNAME is made for you; otherwise add `CNAME bellhop → bellhop-docs.pages.dev` at the DNS host.
4. Push `main` or run the Docs workflow by hand.
