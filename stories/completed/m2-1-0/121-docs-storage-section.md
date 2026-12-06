# ST-121 — A Storage section with a page per store

**Milestone:** M2 · **Epic:** m2-1-0 · **Priority:** should · **Depends on:** ST-120 · **Kind:** docs

## Context

`docs/sql-stores.md` held PostgreSQL, SQLite, SQL Server and the rules for sharing a store on one page, while the Redis store's two pages sat beside it in "Run it in production". On 2026-12-06 the owner asked, using the technical-writer skill, for each kind of storage to have a page of its own, and then for every store, Redis included, to sit under one section.

## Acceptance criteria

- A Storage section in the sidebar and in the index of `docs/README.md`, with an overview page and one page each for PostgreSQL, SQL Server, SQLite and Redis.
- Each store page opens with what it covers, then how to set the store up, and ends with "Next steps".
- No page states less than it did. The content moves and is not rewritten.
- Every link that named a section of the old pages lands on the new one.
- The docs tests pass, and `zensical build --clean --strict` builds with no warnings.

## Notes

Status: done (2026-12-06).

- **Layout.** `docs/stores/`: `README.md` (Choosing a store, with a table comparing the stores: package, nodes, transactional enqueue and wake-ups), `postgresql.md`, `sql-server.md`, `sqlite.md`, `sharing-a-store.md`, plus `redis.md` and `redis-reset.md`, moved with `git mv`. `sql-stores.md` is gone.
- **Sharing a store** got a page of its own, since it applies to every store and is too long for the overview.
- **Waking nodes through Redis** stays on the SQL Server page, because that is the store it is written for. The PostgreSQL page and the overview link to it.
- **Headings** on the store pages drop the store's name, for example "Upgrading from an earlier release" and "Creating a job in your own transaction". `concepts.md` links to the new anchors.
- **Kept where they were:** `redis-key-layout.md` and `redis-scripts.md` stay in "Look things up". About 25 places in `src/Bellhop.Redis` name `docs/redis-key-layout.md` by path, including runtime error messages (`RedisJobStore.MigrationScript`), so moving the page would change a shipped string. `store-conformance.md` stays in "Write a store".
- **Old URLs.** `/sql-stores/`, `/redis/` and `/redis-reset/` no longer resolve. Zensical 0.1.5 has no redirects, and the site is pre-1.0.
- **Checked:** the strict build, the docs unit tests, and a script that resolves every in-site anchor of the built site (1,892, none broken).
