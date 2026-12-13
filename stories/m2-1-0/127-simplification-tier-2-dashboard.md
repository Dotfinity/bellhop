# ST-127 — Simplification review, tier 2: dashboard

**Milestone:** M2 · **Epic:** m2-1-0 · **Priority:** could · **Depends on:** ST-124 · **Kind:** refactor

## Context

Tier 2 of the simplification review (2026-12-08, not committed; tier 1 was ST-124). The dashboard writes its JSON by
hand with private null-or-value helpers copied across views, repeats the keyset-paging check in five endpoints, has two
strict request-body readers, and its UI repeats the pager and the error/loading blocks on every list page. Every item
uses the review's adjusted proposal as re-checked against `a36fc441`. None changes the HTTP contract (`openapi.json`),
tested messages or the UI's test ids.

## Acceptance criteria

- dashboard-tooling-4: one internal `Utf8JsonWriter` extension class (`WriteStringOrNull`, `WriteNumberOrNull`, UTC dates) replaces the private helper copies and the inline scalar null-or-value branches; object-valued branches stay.
- dashboard-tooling-3: the five keyset-paged list endpoints check `after` through one `FindAfterProblem`.
- dashboard-tooling-2: `LaunchRequest` reads its body through `DashboardRequestBody`, which takes the subject and raw-JSON properties; every per-cause problem message is unchanged.
- dashboard-tooling-6: the list pages use shared `<Pager>` and `<LoadState>` components, with every test id, role and label kept; `dist/` and `dist.sha256` are rebuilt.
- Build, tests (including the browser tests) and the gate pass.

## Notes

Status: not started.
