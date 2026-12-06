# ST-119 — Docs a reader can get through

**Milestone:** M2 · **Epic:** m2-1-0 · **Priority:** should · **Depends on:** ST-118 · **Kind:** docs

## Context

The pages under `docs/` are accurate and checked against the code, but hard to read: `production.md` was 15,000 words on one page, the largest pages had dozens of paragraphs over 120 words, and the homepage was a numbered index that never said what Bellhop is. On 2026-12-06 the owner asked for the pages to be rewritten with the humanizer skill, made more concise, and for a homepage that presents the project.

## Acceptance criteria

- No page states less than it did: every fact stays, on the same page or the page its section moved to. Only repetition and accounts of how a page or layout changed before release are removed.
- `production.md` is split into pages by topic, each in the site's sidebar, and every link, test and message that named a moved section points at its new page.
- Sections open with the common case; rare cases sit in collapsed blocks that render on GitHub and on the site.
- The homepage says what Bellhop is and why to use it, shows a job, and leads to getting started first.
- The docs tests pass and `zensical build --clean --strict` builds with no warnings.

## Notes

Status: in progress.

### Decisions

- **Keep facts, restructure.** The owner chose restructuring over deletion: tighter wording, shorter paragraphs, lists and tables, and collapsed blocks for failure corners and rolling-upgrade notes.
- **`<details markdown="1">`, not admonitions.** The pages are read on GitHub too, where `???` and `!!!` blocks show as code. Their indentation would also hide the snippet markers from `SnippetSyncTests`, which needs marker and fence at column 0.
- **The cited tests are collapsed, not cut.** Each "Proved by" line of `concepts.md` sits unchanged in a collapsed block, so `CitedTestsTests` reads it as before.
- **`production.md` stays as a hub.** Released packages log `docs/production.md` in event 4003, and other sites may link to the page, so it lists the pages its sections moved to. Event 4003's message names `docs/alerts.md` from this change on.
