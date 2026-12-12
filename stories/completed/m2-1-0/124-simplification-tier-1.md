# ST-124 — Simplification review, tier 1

**Milestone:** M2 · **Epic:** m2-1-0 · **Priority:** could · **Depends on:** — · **Kind:** refactor

## Context

An exploratory simplification review of the repository (2026-12-08, not committed) found duplication, BCL and library
helpers not being used, and a few dead abstractions. Each finding went past a skeptic reviewer, who narrowed or refuted
the ones that did not hold. Tier 1 is the set that is small, internal-only and already covered by the tests. Every item
uses the reviewer's adjusted proposal. None changes public API, persisted formats, event ids or messages.

## Acceptance criteria

- `JobClient` waits for a completion signal with `Task.WaitAsync(TimeSpan, TimeProvider, ct)`, and `RunTimeout` waits out its grace period without catching a `TimeoutException`.
- `InlineRunner` keeps its deferred jobs in a `Queue<T>` per concurrency key.
- `JobEvent.Of(JobInfo, node, exception)` replaces the three private `EventOf` helpers; the loose-value sites keep named initializers.
- `RetentionCleanupDuty` removes node samples and misses through one batch-removal loop.
- The duty loops whose end-of-pass delay is the last statement end it with `ConfigureAwaitOptions.SuppressThrowing`; `NodeSampler` and the batch pauses are unchanged.
- The in-memory store's gate is a `System.Threading.Lock`.
- `PayloadMetadata.IsSensitive` uses the same attribute lookup as `Attributes<T>`.
- `PayloadMask` has one JSON rewrite walk for masking and removal.
- `StoreText.Truncate` is the one surrogate-safe cut, used by `JobFailure`, `ProgressWriter` and `NotificationSender`; `StoreText.FindProblem` reuses `FindUnstorable`.
- One RFC 9110 token check serves the options validator and the HTTP job rules; the always-masked headers derive from the credential headers.
- The options validator checks `LeaseDuration` through `FindWaitProblem` and has one retention check.
- ~~`PrivateAddresses` tests ranges with `IPNetwork.Contains`.~~ Reverted; see Notes.
- `AddBellhop` registers metrics, and `BellhopMetrics` always takes its meter from the `IMeterFactory`.
- One internal `ObserveFailure` extension replaces the six `ContinueWith(OnlyOnFaulted)` copies.
- The Redis store uses `ToStringDictionary()` for hash replies and one helper for flat field/value replies.
- The Lua `int` formatter is defined once, in a common part every script starts with.
- The conformance kit's query, continuation and evaluation views are single sealed classes.
- Build, tests and the gate pass.

## Notes

Status: done (2026-12-12), but for core-hosting-cross-5, reverted.

- core-hosting-cross-5 reversed a recorded choice: `PrivateAddresses` avoided `IPNetwork` because its `IPAddress` is mutable. The owner chose the swap, but `NoStaticStateTests` fails on it: it deep-checks every static field, and `IPAddress` has a mutable field, so the swap was reverted. The review had not looked at that test.
- core-hosting-cross-6 makes the core reference `Microsoft.Extensions.Diagnostics` directly (`AddMetrics`). The package was already in the closure, and TECH-8 allows any Microsoft.Extensions package; `ChannelHttpClientTests`' pinned reference list gains it.
- redis-7 also turns the inline `string.format('%.0f', ...)` sites into `int(...)`. `DigestPackingTests` loads `Parts/notify.lua` from disk and now puts `Parts/common.lua` before it.
- The gate's failures not caused by this story: the dashboard's `dist.sha256` no longer matches its sources (since `77ce270d`), `LaunchMigrationTests` on PostgreSQL and SQL Server (an anonymous type's property became `_launchedAt` in the private-field rename `fc18b2ba`), and the docs tests reading an untracked Markdown file in the working tree. BulkCreate, ThrottleRace, Redis Scn504 and SQL Server ClaimCost each failed once on one target and passed on a rerun.
- `PayloadMask.SensitiveValues` stays visible, against the review's proposal to make it private: the test of the values' longest-first order reads the list, which `SensitiveValueMasker` does not expose. `MaskerFor` goes through `TryGetMasker`.
- Left out on purpose, as the review advised: `JobLogLineBuilder.Storable` (cuts then repairs, by design), `NodeSampler`'s delay (code follows it), the `RetentionCleanupDuty` batch pauses (their cancellation must propagate), `RedisResult.ToDictionary` (case-insensitive by default), the `Locked<T>` helper for the in-memory store, and aggregating option failures.
