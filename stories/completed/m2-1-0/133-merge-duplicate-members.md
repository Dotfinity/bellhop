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

Status: done (2026-12-21); the full gate runs once, after ST-135.

- **The merged success write keeps `result` without a default**, as `parameters` beside it: a store's caller says null
  on purpose, and `ct` stays last and required like on every other member. `MarkJobSucceededAsync(id, token, node,
  parameters, result, ct)`.
- **A null result runs what it ran before.** Every store already sent both members through one private method that chose
  its statement by `result is null`; that method is now the member. No SQL and no script changed.
- **The capability flag stays** (owner's decision). `ResultWrites` still reads `StoreCapabilities.ResultStorage` only for
  a run with a result, and gives null to a store without it. The member documents that such a store throws
  `NotSupportedException` when it is given one, as the removed member did.
- **A null result is no longer an argument error.** `TheArguments_AreChecked` in the result conformance dropped that
  case and now checks that a null result marks the job succeeded and stores none. Every other case is unchanged.
- **The manager keeps `IRecurringJobManager.GetLastOutcomeAsync`**; only the store's member is gone. The two store
  members were compared in all five stores before the switch: they agree on an unknown name, a name with no outcome, a
  name another namespace holds, and a cancelled call. They differ on a name no store can keep: the single read gave null,
  the plural one throws `ArgumentException`. The manager checks the name by the same rule first, so nothing changes for
  its callers. A store that returns null instead of a dictionary now fails with an `InvalidOperationException` that names
  it, as the manager's list reads do; `RecurringStopTests` covers it.
- **The conformance check of the plural read compared it with the single one.** It now checks each outcome against the
  run that caused it (kind, occurrence, instant, job, time), and is renamed
  `LastOutcomes_AreTheOutcomesOfTheNamesGiven_ARemovedJobsIncluded`. Tests that follow one name use the internal helper
  `LastOutcomeRead.LastOutcomeAsync` in the conformance package.
- **The provider constants went too** (`BellhopSchema.Postgres`, `.SqlServer`, `.Sqlite`): nothing else used them. The
  tests of the provider argument were removed with it. A start failure now names, for example,
  `BellhopSchema.GetScript(fromVersion: 0, schema: "bellhop") in the Bellhop.PostgreSql package`.
- TECH-47 and the open CLI story (ST-086) name the new signature. Completed stories and earlier changelog entries keep the
  old names, as history.
- All three are breaking for third-party stores or callers of `GetScript`, so the compatibility baseline has to accept
  them.
