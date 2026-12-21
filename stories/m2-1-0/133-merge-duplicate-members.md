# ST-133 — Merge duplicate public members

**Milestone:** M2 · **Epic:** m2-1-0 · **Priority:** should · **Depends on:** ST-130, ST-131 · **Kind:** refactor

## Context

Two members mark a job succeeded, one name's last outcome has a member beside the one for many, and
`BellhopSchema.GetScript` takes a provider that can have one value. The owner chose to merge them before 1.0.0 freezes
the API; it ships as 1.0.0-rc.2.

## Acceptance criteria

- `IJobStore.MarkJobSucceededAsync` takes an optional result; `MarkJobSucceededWithResultAsync` is gone.
- `GetLastOutcomeAsync` is gone; callers use `GetLastOutcomesAsync`.
- `GetScript` takes no provider in any SQL package, and start failures name a call that works.
- Docs, specs, the skill and the conformance suite match.

## Notes
