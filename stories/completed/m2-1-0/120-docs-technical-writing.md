# ST-120 — Docs written for the reader, without the test citations

**Milestone:** M2 · **Epic:** m2-1-0 · **Priority:** should · **Depends on:** ST-119 · **Kind:** docs

## Context

ST-119 restructured the pages under `docs/` for scanning but kept every "Proved by" test citation, collapsed, because `CitedTestsTests` required one in each section of the concepts page. On 2026-12-06 the owner asked for the pages to be improved with the technical-writer skill and for the test citations to go: a reader of the docs does not need the names of the tests behind a claim.

The owner chose, the same day: polish plus restructure (content may move between pages), every kind of test-proof text removed, `CitedTestsTests` deleted, and British spelling throughout.

## Acceptance criteria

- No page cites a test as proof of a claim. What a reader acts on stays: the testing page, the conformance suite's page, advice about the reader's own tests, and which server versions are tested.
- HTTP jobs, masking, the Redis reset and the Redis script rules each have a page of their own, in the sidebar and in the index of `docs/README.md`; links that named their old sections still land.
- Every page opens by saying what it covers and ends with where to go next; a task with ordered steps is a numbered list.
- One term per concept and one spelling (British) across the pages.
- No page states less than it did, other than the test citations.
- The docs tests pass and `zensical build --clean --strict` builds with no warnings.

## Notes

Status: done (2026-12-06); the owner reviews the wording and the list under "Left for the owner".

### What changed

- **Citations.** The 25 collapsed "Tests that prove this" blocks (206 test names) are gone from `concepts.md`, `alerts.md` and `dashboard.md`, with the sentences that said a test checks a page (`options.md`, `event-ids.md`, `redis-key-layout.md`, `recipes.md`) and the homepage's "How these pages are kept true". `CitedTestsTests` is deleted.
- **Four new pages**, each moved out of a page it did not belong on: `http-jobs.md` and `masking.md` from `concepts.md`, `redis-reset.md` from `health-checks.md` and `redis.md`, `redis-scripts.md` from `redis-key-layout.md`. The concepts page's sections keep their names and anchors and are ordered in six groups that its intro lists.
- **Sidebar.** `zensical.toml` has the homepage's four groups in the homepage's order.
- **Every page** opens with what it covers and ends with "Next steps" (the three index pages aside). Sentences over about 35 words are split; tasks are numbered steps (creating an API key, hashing a password, acknowledging a reset, registering HTTP jobs); the health check's status table is two lists.
- **Headings renamed**, none linked from outside its page: `getting-started.md` "Program.cs" to "Add Bellhop to the application" and "Next" to "Next steps"; `dashboard.md` "A creation time range given alone" to "Filtering the jobs list by creation time alone" and "A replaced client or manager" to "Applications that replace the client or a manager"; `prometheus.md` "Things to know" to "Queue depth and label cardinality"; the script rules' "Short", "Lua", "Loading", "Parts", "Time from the caller" and "Declared keys" to "Bounded work", "The Lua subset", "Loading scripts", "Shared parts", "Time comes from the caller" and "Every key is declared".
- **Outside `docs/`:** the doc comment on `RedisScript` names `docs/redis-scripts.md`, and the bellhop skill's page table has the new pages.

### Facts corrected, each settled by the code

- `store-conformance.md`: 30 suites, not 27 (`Bellhop.Storage.Conformance` has 30, as the page's table does).
- `event-ids.md`: the core package's job events have 2000 to 2999 (`EventIdCatalogueTests`' range and `BellhopLog`'s "the 2000s").
- `sql-stores.md`: the Redis store is among the stores that keep namespaces (`RedisJobStore` reports `StoreCapabilities.Namespaces`).
- `dashboard-access.md`: the key-creation and revocation endpoints answer 403 to a caller an API key authenticates (`DashboardApiKeys.CreateAsync`, `RevokeAsync`).
- `dashboard.md`: a section for the notifications page, from what `alerts.md` states and the test endpoint's operate permission.
- `redis-key-layout.md`: TIME left the sentence about the commands StackExchange.Redis sends on its own; the command table has it.
- `redis.md`: "Tier 2", a term of the specs no page defines, is dropped; the sentence keeps that 1.0 does not test Kvrocks.
- `concepts.md`: `EnqueueOptions.Transaction` works on PostgreSQL, SQL Server and SQLite, not PostgreSQL alone.

### Verified

- `bash eng/gate.sh --kind unit` passes: audit, build, pack and 7,272 unit tests, among them the snippet, option, event id and key layout checks that read the pages.
- `Bellhop.Docs.Integration.Tests` passes (the JSON blocks read from `concepts.md`, `alerts.md`, `dashboard-access.md` and `prometheus.md`), as do the Redis integration classes that parse `redis-key-layout.md`, `JobHashAndChannelLayoutTests` and `LayoutMigrationTests`.
- `zensical build --clean --strict` reports no issues, and every relative link and anchor of the 24 pages resolves.
- Not run: the remaining integration tests and the e2e tests. The change is Markdown, one doc comment and one deleted unit test.

### Decisions

- **The cited tests are cut.** This reverses ST-119's "collapsed, not cut". `CitedTestsTests` is deleted with them; NFR-25 asks for the concepts page and its sections, not for citations, and stays covered by the tests of `Bellhop.Docs.Integration.Tests` that carry its trait.
- **The Redis reset is a page, not a section of `redis.md`.** An operator whose health check went Degraded gets one page in order, from detection to acknowledgement. `health-checks.md` keeps its two Redis headings, so its anchors hold.
- **No stub for HTTP jobs on the concepts page.** Nothing linked to the section, and the intro names the page.
- **Spelling is British**, with two exceptions that keep the .NET API's spelling because the reader types them: serialize and its forms, and authorization. "MIT license" stays as the licence's name.
- **KB and MB** everywhere, meaning 1,024 and 1,048,576 bytes; `options.md` gives each limit's exact byte count.
- **One term each:** "dead letter" is the noun and "dead-letter" the verb; an operator changes things and a viewer looks; the JSON API's addresses are `{path}/api/...`, with `{path}` explained once per page. The feature is "alerts" and its section, rules and events are "notification"; `alerts.md` says so up front.
- **Untagged fences stay untagged.** `DocSnippets` allows only `csharp`, `json`, `bash` or none, so the SQL, ACL and redis-cli blocks keep no language.

### Left for the owner

Looked wrong or unclear, and the code did not settle them in a line:

- Root `README.md` (outside this story): line 12 lists Garnet, Dragonfly and Kvrocks as servers the Redis store runs on, while `docs/redis.md` lists what 1.0 supports and says Kvrocks is not tested yet. It also says "license checks" where the docs now say "licence".
- `sql-stores.md` and `alerts.md` say "this release" and "the release before" throughout their rolling-upgrade notes, beside `upgrading/README.md`'s "1.0 is the first supported release". They carry upgrade rules, so they were tidied, not rewritten.
- `alerts.md`: a node "on version 4" that starts with `AutoMigrate` off, beside the rule that this release refuses to start below version 19 (from ST-119); "Nodes of releases before version 14" mixes a release with a schema version; "Neither store ever removes a rule's versions" names no stores; "The statements rewrite every row of the three tables" stands above a block that updates four.
- `dashboard-access.md`: "as a stream does after a sign-out" beside "There is no sign-out".
- `dashboard.md`: "walks the index of one filter it gives".
- `concepts.md`: "Retention keeps every member of a batch that is open or completed" beside the removal of a completed batch; the states "awaiting" and "unroutable" in the unique-key rule before either is explained; "`ReplaceSchedule` does the same, because it has nothing to move when nothing is scheduled".
- `redis-reset.md`: workers "join silently" with an event logged for it. `redis-scripts.md`, under "Bounded work": the alert-rule item's last clause.
- `getting-started.md`: `[JobName("SendFollowUpEmail")]` where every other job name is kebab-case (the snippet and the acceptance run would change with it).
- `migrating-from-hangfire.md`: "with its handler beside it" above a snippet that shows only the job type.
- `recipes.md`: licensing claims about MediatR, Mediator and DistributedLock, which go stale.
- `masking.md` has no code block; it needs a snippet region of its own to show one.
