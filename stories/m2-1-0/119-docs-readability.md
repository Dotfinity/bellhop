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

Status: done; the owner reviews the wording.

### What changed

- `production.md` is a hub. Its sections are `health-checks.md`, `dashboard-access.md`, `dashboard.md`, `sql-stores.md` and `alerts.md`.
- Every page but `diagnostics.md` was restructured. No paragraph outside a table is longer than 90 words; before, 23 paragraphs of the production page and 35 of the Redis key layout page were over 120.
- The pages are not shorter in words. Their sentences were already terse, and lists, headings and collapsed blocks add markup. What a reader meets before opening a collapsed block is shorter: the SQL stores page shows about 2,100 words of 3,400.
- Removed as repetition or history: the second statement of the oldest schema an alerts node starts on (alerts), the account of how the layout-1 rows were refined before release and a second description of the packed-list encoding (Redis key layout).
- Fixed in passing: two links to the unpublished `snippets/` folder that were broken on the site, and a JSON block indented inside a list on the alerts page, which the snippet check did not read.

### Found, not changed

The rewrite did not correct facts. These looked wrong or unclear and are the owner's to settle:

- `store-conformance.md` says "each of the 27 suites"; its table has 30 rows.
- `sql-stores.md` lists the stores that keep namespaces without Redis, and later says how Redis keeps them.
- `alerts.md` says a node on schema version 4 starts with `AutoMigrate` off, beside the rule that this release refuses to start below version 19, without saying the first is a node of an older release.
- `dashboard-access.md` describes the JSON API's key-creation endpoint beside "a key never creates or revokes a key", without saying the endpoint needs a signed-in operator.
- `dashboard.md` lists "Notification deliveries" among the lists, but no section describes a notifications page.
- `event-ids.md` gives the core package 1000 to 2499; `EventIdCatalogueTests` allows it 1000 to 2999.
- `redis-key-layout.md`, under Commands: "Of these, the store's own code sends only TIME, ..." but TIME is not in the list "these" refers to.

### Decisions

- **Keep facts, restructure.** The owner chose restructuring over deletion: tighter wording, shorter paragraphs, lists and tables, and collapsed blocks for failure corners and rolling-upgrade notes.
- **`<details markdown="1">`, not admonitions.** The pages are read on GitHub too, where `???` and `!!!` blocks show as code. Their indentation would also hide the snippet markers from `SnippetSyncTests`, which needs marker and fence at column 0.
- **The cited tests are collapsed, not cut.** Each "Proved by" line of `concepts.md` sits unchanged in a collapsed block, so `CitedTestsTests` reads it as before.
- **`production.md` stays as a hub.** Released packages log `docs/production.md` in event 4003, and other sites may link to the page, so it lists the pages its sections moved to. Event 4003's message names `docs/alerts.md` from this change on.
