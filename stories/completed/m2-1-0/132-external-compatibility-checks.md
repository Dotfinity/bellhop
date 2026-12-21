# ST-132 — Use an external tool for API compatibility

**Milestone:** M2 · **Epic:** m2-1-0 · **Priority:** could · **Depends on:** — · **Kind:** refactor

## Context

The OpenAPI comparison is a general tool written in-house. The regex check of PostgreSQL migrations overlaps the
catalog comparison. The owner chose on 2026-12-21 to replace them, the OpenAPI one only if an external tool is shown to
do what is needed. This reverses ST-129's decision to leave them.

## Acceptance criteria

- A pinned oasdiff is run against every existing breaking and compatible case, and the result is recorded in Notes.
- Only if it judges every case the same, by configuration alone, it replaces the in-house comparison, in the gate and in CI.
- The regex migration check is gone only if the catalog comparison catches the destructive schema changes it caught; the
  released-hash pins, numbering and embedded-file tests stay.

## Notes

Status: done (2026-12-21): neither gate was met, so both checks stay.

**Outcome (2026-12-21): both in-house checks stay.** Neither gate was met, so no code, script or CI job changed. The
comparisons below were run with throwaway code that is not in the repository.

### OpenAPI: oasdiff v1.46.0

Image `tufin/oasdiff:v1.46.0@sha256:67581554d27e2ea46d16723da327be473d4d5480541f57dabb91fee8a7ae06cf`. Every document pair
that `OpenApiCompatibilityTests` compares was dumped with the in-house verdict: 100 pairs, 67 breaking and 33 compatible.
The pass criterion was only whether oasdiff failed the pair, not its wording.

| Configuration | Pairs judged the same |
|---|---|
| Defaults, `breaking --fail-on ERR` | 74 of 100 |
| Severity file: every check reported on a breaking pair and on no compatible one is an error, the rest info | 91 of 100 |
| The same, with `request-property-removed` and `api-schema-removed` also errors | 93 of 100, the best found |

`--match-inline-refs=false` and `--auto-upgrade` changed no verdict of the second row, and `--flatten-allof` lost one more
pair. The two inputs of the refusal test, a `$ref` to nothing and a file that is not JSON, are errors in oasdiff too. The
comparison with the release baseline is not among the pairs, because it skips (see below).

No configuration can match these five, since oasdiff reports no change at all for them:

- a field removed from an event-stream payload, a schema no operation reaches (the real `JobStreamDetail`, and the small
  `Event` document): only the removal of the whole schema is reported;
- a pattern changed, and a pattern added, on the schema of a request body;
- a `not` that holds a `$ref`, which the in-house rule refuses to judge; its two documents are identical, so this one is
  no loss.

Two more checks answer the same for a breaking and a compatible case, so either severity is wrong for one of them:

- `request-property-removed`: breaking when the schema refuses unknown properties (`ScheduleEdit.timeZone` and the small
  document), compatible when it takes them;
- `api-schema-removed`: breaking for an event-stream payload (`JobLogUpdate` and `Event`), compatible for a renamed
  component.

The event-stream payloads decide it: they are part of the dashboard's API, and oasdiff would let a removed field through.

### PostgreSQL migrations

Each statement of `Check_RefusesAMigrationThatRemovesRenamesOrNarrows` and `Check_RefusesAnyOtherReplacementOfAUniqueIndex`
was run on a schema migrated to version 20, and the catalog snapshots before and after were compared with
`SchemaCompatibility`. Statements PostgreSQL refused as written were run again with CASCADE or a table or column that
exists, except the change of `state` to text and of a column that does not exist, which PostgreSQL refuses on this schema
by itself. Every drop, rename, narrowed type, NOT NULL, added constraint, unique index and index replacement was reported.

Two destructive `ALTER` statements were not, so the regex rules stay:

- `ALTER SEQUENCE lease_tokens RESTART`: tokens already issued are issued again, which the lease checks of both releases
  rely on never happening. `SELECT setval(...)` does the same and is missed too;
- `ALTER COLUMN timeout_ticks TYPE bigint USING timeout_ticks / 10`: the type stays, but every stored value changes meaning
  for the release before.

Also not reported: `UPDATE`, `DELETE` (both an accepted loss) and `TRUNCATE`, `GRANT ... TO PUBLIC`, and a new view made with
`CREATE OR REPLACE`, which breaks nothing.

A second reason: every catalog comparison against the baseline is skipped today. The baseline is 0.1.0 and the build 1.0.0,
another major, so without the regex rules nothing would check a new migration until the baseline moves to a 1.x release.
The JSON API's comparison with the baseline skips for the same reason.

If the owner accepts losing the two `ALTER` forms as well, the rules can go once the baseline is a 1.x release.

### Verified

`AdditiveMigrationTests` passes, and `SchemaCompatibilityTests` for PostgreSQL skips as described (76 passed, 18 skipped
together with the throwaway test, net10.0). The solution builds without warnings. No coverage was lost.
