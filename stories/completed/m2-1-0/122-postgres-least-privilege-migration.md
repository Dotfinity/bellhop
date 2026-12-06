# ST-122 — PostgreSQL: a role that owns its schema migrates without CREATE on the database

**Milestone:** M2 · **Epic:** m2-1-0 · **Priority:** must · **Kind:** bug

## Context

PostgreSQL checks `CREATE` on the database before it evaluates `IF NOT EXISTS` in `CREATE SCHEMA IF NOT EXISTS`. Migration 0001 ran that statement unconditionally, so a least-privilege install, where a DBA creates the schema with `CREATE SCHEMA bellhop AUTHORIZATION app_role` and the role has nothing on the database but `CONNECT`, failed to start with 42501 although nothing needed creating. The script from `BellhopSchema.GetScript(BellhopSchema.Postgres, 0)` failed the same way. Found by an application's security audit after it moved to 1.0.0-rc.1; its deploy guide worked around it with a first start as superuser and an ownership transfer.

## Acceptance criteria

- A node with `Bellhop:AutoMigrate` on, signed in as a role that owns a pre-created schema and has no database `CREATE` (and no `TEMPORARY`), starts and migrates to the expected version, leaving the same schema as any other migration.
- The same role applies the script from `GetScript(..., 0, schema)`, twice, with the same result.
- A role with database `CREATE` on an empty database still creates the schema, owned by itself; one without it fails with 42501 and creates nothing.
- The schema name is put into the SQL only as the migration's existing `{schema}` placeholder: no new injection surface.
- `docs/stores/postgresql.md`, `docs/options.md`, the changelog and the bellhop skill describe the setup.

## Notes

Status: done (2026-12-06).

- The guard is a `DO` block: `IF to_regnamespace('{schema}') IS NULL THEN CREATE SCHEMA IF NOT EXISTS {schema}; END IF;`. `{schema}` renders as the quoted identifier, which `to_regnamespace` parses, so reserved words such as `user` work and no second placeholder is needed. `SchemaName` allows only `[a-z0-9_]`, so the literal cannot be broken out of. `IF NOT EXISTS` stays inside the block for a DBA creating the schema at the same moment; the migration lock is unchanged.
- **Migration 0001's pinned hash changed.** `AdditiveMigrationTests.Released` forbids editing a released migration because nodes that applied it never apply the edit. Here there is nothing to apply: the edit changes only whether `CREATE SCHEMA` is issued, and every schema the old text could create is the one the new text creates. The pin was updated with a one-line reason rather than a new migration, which could not help: 0001 is the migration that fails.
- Migrations 0002 to 0020 only create, alter and index objects inside the schema, and the store's runtime SQL uses no temporary tables, extensions or objects outside it, so ownership of the schema is all they need. The test role has `TEMPORARY` revoked too.
- Tests: `LeastPrivilegeMigrationTests` (PostgreSQL integration), with the `AppRole` helper in `TestSupport`.
- Reviews: the code review found no correctness issue; its test-hygiene points were applied (the suite's canary password for the role, the role dropped when a setup step fails, the pin's summary names when a re-pin is allowed). The security review found nothing exploitable; `to_regnamespace` is called as `pg_catalog.to_regnamespace` so a function on the search path cannot stand in for it. It also noted, outside this change, that the store's runtime `nextval('...')` calls are unqualified (the CVE-2018-1058 pattern where PUBLIC may create in `public`, PostgreSQL 14 and earlier): left for a story of its own.
- Gate (2026-12-06, `.claude/worktrees/pg-least-privilege/artifacts/gate-final.log`): the PostgreSQL suite passed but for the two `ThrottleRaceTests` in `bugs-to-fix.md`. The only failure from this change, the docs' `sql` block language, was fixed (a plain block), and the Schema namespace (290 passed) and the docs tests (522 passed) were rerun. Not from this change: the SQL Server container crashed as it started, so its suite and RedisNotifications' failed at their fixtures; Redis timeouts and three core timing tests under load; and `DashboardAssetTests.TheBuild_MatchesTheFrontEndsSources`, though no dashboard file changed.
