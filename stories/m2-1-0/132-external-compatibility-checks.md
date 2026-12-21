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
