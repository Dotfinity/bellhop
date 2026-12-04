# ST-109 — Give the Redis store and its tests feature folders

**Milestone:** M2 · **Epic:** m2-1-0 · **Priority:** must · **Depends on:** ST-106, ST-107, ST-108 · **Kind:** refactor

## Context

See ST-106 for the owner's 2026-12-05 decision. `src/Bellhop.Redis` has 71 files at its root, 27 of them partials of RedisJobStore. `tests/Bellhop.Redis.Tests` has 131 at its root.

## Acceptance criteria

- `src/Bellhop.Redis` has these folders, each its own namespace:
  - `Hosting/`: BellhopRedisBuilderExtensions, still in `Bellhop` with the IDE0130 pragma.
  - `Storage/`: RedisJobStore with all its partials, together, plus the record and field types.
  - `Keys/`: key layout, prefix and layout migrations.
  - `Scripts/`: the C# script types, beside the .lua files already there.
  - `Server/`: connection, detection, probing, readiness, time offset.
  - `Reset/`: generation, reconciling state, resolution plan, store state.
  - `Notifications/`: notification records, notifying store, wake publisher, wakeups.
  - The root keeps RedisStoreOptions, RedisNotificationOptions and RedisLog.
- The embedded script resource names (`Bellhop.Redis.Scripts.*`, `Bellhop.Redis.ScriptParts.*`) are unchanged.
- `tests/Bellhop.Redis.Tests` has `Conformance/` (every \*ConformanceTests), folders that mirror src (`Storage/`, `Keys/`, `Scripts/`, `Server/`, `Reset/`, `Notifications/`), `Performance/` (cost, footprint, scale) and `Dashboard/`. `TestSupport/` stays.
- Every csproj that links a moved file points at its new path.
- No behaviour changes. Strings that hold a moved type's full name are updated. Each move shows as a rename. The Redis and RedisNotifications tests and the gate pass.

## Notes

Status: not started
