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

Status: done (2026-12-13).

- dashboard-tooling-4: `Views/Utf8JsonWriterExtensions` replaces 8 private helper copies (JobJson and RecurringJson 2 each, NodesJson 2, DashboardLaunches, `WriteDuration` in DashboardNotifications) and the 21 inline scalar branches, the store reset's `acknowledgedAt` among them. A `next` written from a condition is now `WriteStringOrNull("next", more ? key : null)`. The 12 object-valued null branches stay.
- dashboard-tooling-3: the helper is `Endpoints/DashboardPaging.FindAfterProblem`, not `DashboardPages`, which the browser tests already use as a helper name. It takes each list's `ListParameters`, which `DashboardEndpointTests` checks against the OpenAPI document, so the endpoint and the test still read the same array. Each list keeps a one-line `FindPageProblem` naming its list, its key and the key's check; the nodes list calls it from two endpoints. The optional `ReadRequiredAsync` was not done: the guards' texts differ and only reach the log and a 500.
- dashboard-tooling-2: the raw-JSON properties are returned in `values` as their JSON text, as numbers already are, rather than with a separate flag: the text starts at the value's first token, so `LaunchRequest` tells an object by its leading `{`. `JsonSerializerOptions.Strict` was not used, as planned.
- Behaviour, dashboard-tooling-2: the reader reads as it goes, where `JsonDocument` parsed the whole body first, so a launch body with an unknown, repeated or non-string property before a later syntax error now names that property ("does not take", "more than once", "is not a string") instead of "not a JSON object". Both are 400s, and no test pins the order. A launch body whose property name is an invalid escape, such as a lone surrogate, threw `InvalidOperationException` from `JsonProperty.Name`; it is now "not a JSON object", as for an action (`DashboardRequestBodyTests` covers it).
- dashboard-tooling-6: `<Pager>` serves the 8 list pagers (jobs and dead-letters pass their filter hrefs) and `<LoadState>` 12 error/loading pairs. Narrowed from 15: the job page puts its heading between the error and "Loading…", and the launch page's job-type error sits outside the section its "Loading…" is in, so either would move a block on the page; both, and the overview's "Loading…" (no error block), keep their own markup. Every test id, role and label is unchanged; `editor-error` (`role="alert"`) is left out. `dist/` and `dist.sha256` were rebuilt with `npm run build`.
- Gate (one run, under the shared lock, while other story agents ran theirs): build, pack, audit and every dashboard project passed (`Bellhop.Dashboard.Unit/Integration/E2E.Tests`, the browser tests included). 14 failures, all store race, timing or load tests that run no dashboard code (this story's diff touches only `src/Bellhop.Dashboard` and its tests): PostgreSQL ThrottleRace x5, BulkCreate, ClaimCost, BatchRace, ClaimById and the jobs stream through the PostgreSQL store (a job still processing when read, net10 only); Redis BulkCreate (5000), ThrottleIndexProperty (a 5 s Redis timeout) and ResetDetection; SQL Server RequestRecording (a poll timeout). Rerun filtered: the PostgreSQL jobs stream, BatchRace, ResetDetection and RequestRecording passed; ClaimById failed a different case and ThrottleIndexProperty different seeds, again on timeouts. Before the gate, `ThrottlesPageBrowserTests` failed once with Playwright's "Cannot fast-forward to the past" and passed on a rerun.
