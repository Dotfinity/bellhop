# Simplification backlog

Candidates from the 2026-12-21 complexity audit that are **not** being changed now. The numbers are the ones used when
the owner chose; 4, 5, 7, 20, 27, 32 and 35 were ST-130 to ST-135, and 28 went away with 20. Line counts are
approximate. "Code" means the claim was checked in the source, "audit" that it still has to be before acting on it.
**[API]** removes public surface, so after 1.0.0 it waits for 2.0.

## Decided: keep

| # | What | Checked |
|---|---|---|
| 2 | `IJobStore.GetRecurringMissesAsync`, which production never calls: nothing else shows what a store keeps of a miss. ST-136 removed the other six members this row held [API] | code |
| 3 | `IJobIndex` add, remove and count, which Bellhop never calls but applications can inject (284 lines) [API] | code |
| 6 | `StoreCapabilities.ResultStorage` and `Namespaces`, which every built-in store reports [API] | code |
| 7 | The three copies of the SQL stores' alert-rule evaluation flow. ST-134 shared it in one base class: 203 of 2,279 lines fewer (9%), but each store had 14 overrides and one evaluation was spread over two files | code |
| 35a | The in-house OpenAPI comparison (1,300 lines with its tests). ST-132 tried oasdiff v1.46.0: at best 93 of 100 cases judged the same, and it misses a field removed from an event-stream payload | code |
| 35b | The regex check of PostgreSQL migrations (275 lines and its cases). ST-132 found the catalog comparison misses a restarted sequence and a type change whose USING rewrites values, and it skips until the release baseline is a 1.x release | code |
| 38 | Eight more merges of `IJobStore` members (claims, unroutable jobs, alert reads, throttle reads, dead letters, node reads, creates, retention), which ST-136 examined and turned down one by one; its notes say why [API] | code |

## Open: core

| # | What and why | Trade-off | Suggested | Checked |
|---|---|---|---|---|
| 8 | `JobClient`, retention and the trigger re-check counts, nulls and batch shape in store answers (180 lines) | A broken third-party store fails with an obscure error. Keep the guard against a page that never advances | Remove | code |
| 9 | 22 `*StillFailing`/`*StillDetected` events log a failure already logged, at Debug (150-175 lines) | Documented event ids go. One event with a level parameter replaces each pair | Merge | code |
| 10 | The same try/catch is repeated in every background duty, five times in `HeartbeatDuty` (60-80 lines) | None; do it with 9 | One helper | code |
| 11a | Pending-tag tracking in `JobContext.AddTagAsync` (50 lines) | Two adds of one tag at once cost a second harmless write | Remove | code |
| 11c | Middleware filter cache in `JobExecutor` (17 lines) | `appliesTo` runs per execution | Remove | code |
| 11d | Hand-written CIDR matching in `PrivateAddresses` (28 lines) | Security check: its address tests, scoped IPv6 included, must pass on `IPNetwork.Contains` | Replace | code |
| 11e | Reload counters over `IOptionsMonitor` in `DeclaredRecurringJobs` and `NotificationRules` (20 lines) | None expected | Compare instances | audit |
| 12 | `ClaimLoop.EarlierTryMarkedAsync` replays history to recognise a write whose reply was lost (65 lines) | A rare lost reply loses its event and metric; stored state is safe | Remove | audit |
| 13 | `ClaimLoop.RenewForWriteAsync` renews a lease once for a late outcome write (65 lines) | Without it a finished job can run again after a long outage | Keep | audit |
| 14 | Exact wake-up for near-due recurring jobs in `RecurringTrigger` (55 lines) | Starts up to one poll late | Keep | audit |
| 15 | Startup guard against nodes older than namespaces (33 lines) | Those previews were never published | Remove | audit |
| 16 | `HealthyAfterPasses` and the forced Degraded step (75 lines) [API] | Spec'd; stops status flapping, which orchestrators also do | Remove | audit |
| 17 | `IRequestHeaders` and `CorrelationIdHeader` (80 lines) [API] | `ICorrelationIdAccessor` does the same with a few lines of application code | Remove | audit |
| 18 | Deferral of key-blocked jobs in inline execution (90 lines) | Documented in docs/testing.md; users' tests may rely on it | Keep | audit |

## Open: Redis

| # | What and why | Trade-off | Suggested | Checked |
|---|---|---|---|---|
| 19 | Layout-migration lock, polling and two scripts around one migration that only records version 1 (160 lines) | A version 2 that rewrites keys must bring its own lock | One write | code |
| 21 | Re-creating running jobs' records after a flush (680 src, 970 test lines) | Those runs lose their outcome, and a handler that ignores cancellation could overlap a duplicate. The specs record it as the owner's choice | Remove | audit |
| 22 | The per-heartbeat rewrite of the reset record (100 lines); the whole acknowledgement workflow is 440 | Covers only a second loss that no node detected | Drop the rewrite only | code |
| 23 | Per-node working lists, written on every claim and end and never read (25 lines) | rc.1 nodes may leave stale entries | Remove | code |
| 24 | Queue and recurring-job names stored both as a set and as a sorted set | rc.1 nodes read the plain sets, so removal breaks a rolling upgrade | Keep | code |
| 25 | Hash tag and namespace check of every key of every script call (48 lines) | Catches mixed namespaces, which the server would not | Debug builds only | code |
| 26 | One wake channel per queue, same-connection recognition, in-flight call tracking (220 lines) | Failover and concurrency code; benchmark first | Keep | audit |

## Open: SQL stores

| # | What and why | Trade-off | Suggested | Checked |
|---|---|---|---|---|
| 39 | The index `api_keys_expiring`, which nothing reads since ST-136 decides an API key's expiry from its date | Dropping it alone is not worth a migration | Drop with the next one | code |

## Open: tests, CI and specs

| # | What and why | Trade-off | Suggested | Checked |
|---|---|---|---|---|
| 29 | Benchmark harness tests of formatting and machine details (1,300 lines), and seven committed result files (500) | Keep the arithmetic and redaction tests | Trim | audit |
| 30 | PostgreSQL 18, SQL Server 2025 and Redis 7.2 run in both the build job and the matrices | None | Drop from the matrices | code |
| 31 | TLA+ models: 400 files, 18,800 lines with their records; nothing runs them and `run_tlc.py` is not in the repository | Six comments cite the `.tla` files | Keep `.tla` and the requirement JSON | code |
| 33 | Conformance tests that only forward to a method of the same name (600 lines) | Large mechanical diff | Keep | code |
| 34 | 352 linked test-helper files (300 project-file lines) | Touches many projects | Keep | audit |

## Open: dashboard

| # | What and why | Trade-off | Suggested | Checked |
|---|---|---|---|---|
| 36 | `AddLaunchEditor`, used only by its docs, snippet and tests [API] | A removed extension point | Keep unless nobody wants it | code |
| 37 | The API-key and basic-auth guards end in the same steps (20 lines) | Auth tests cover it | Share one method | audit |

## Rejected

- Squashing the PostgreSQL migrations into one: 1.0.0-rc.1 is published, so databases at its versions may exist.
