# Changelog

Every release of the Bellhop packages has one entry here, newest first. All the packages ship at one version, so one entry covers them all. The format follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and the versions follow [Semantic Versioning](https://semver.org/spec/v2.0.0.html): within a major version no release removes or narrows a public API, an option, a configuration key, a table, a Redis key or a JSON API field. A major release names its breaking changes, with an upgrade guide, in [docs/upgrading](docs/upgrading/README.md).

## [1.0.0] - Unreleased

The first supported release. The compatibility promises start here. The 0.1.0 preview builds of the first milestone were never published, so 1.0.0 has no upgrade guide or breaking-change list from them. Their APIs were also never deprecated before they changed.

### Added

- **Workflows:** continuations, chains and batches, with bulk results and waiting for them; inline continuations; transactional enqueue on the SQL stores and through Entity Framework Core (`Bellhop.EntityFrameworkCore`).
- **Throttling:** concurrency keys and rate limits (`[Concurrency]`, `[RateLimit]`, `IThrottleManager`).
- **Jobs:** tags and correlation ids, captured logs and progress, namespaces, HTTP jobs (`HttpRequestJob`, inside the core package), and recurring jobs configured from `appsettings.json` with validity windows.
- **Alerts:** `AddAlerts()` with webhook, Slack, Teams and logger channels, cooldowns, digests and alert events.
- **Analyzers:** `BELLHOP001` to `BELLHOP005` travel in the core package, listed in [docs/diagnostics.md](docs/diagnostics.md).
- **Stores:** SQL Server (`Bellhop.SqlServer`), SQLite (`Bellhop.Sqlite`) and Redis (`Bellhop.Redis`), beside PostgreSQL and the in-memory store.
- **The store conformance suite:** `Bellhop.Storage.Conformance`, the checks every store in this repository passes, for a store written outside it. Its `ConformanceStore.ClockStepBack` (zero by default) tells the time checks how far a store's clock can step back between two calls when the clock cannot be frozen, as SQL Server's `SYSUTCDATETIME()` cannot. Four suites are new since 1.0.0-rc.1: `OccurrenceConformance`, `StoppedOccurrenceConformance`, `LastOutcomeConformance` and `JobCountsConformance`; their tests are virtual, so a store whose engine legitimately differs can override one.
- **Dashboard:** roles with view and operate permissions, API keys, basic authentication with lockout, launching jobs from the dashboard, job logs and the job graph, tags and throttles pages, the nodes page, and a recurring job builder. Every list is paged. The JSON API is described by an OpenAPI document served with it.
- **The store contract:** `IJobStore` gains the members that the features above need. A store written outside this repository implements them, and the conformance suite checks them:
  - workflows: `CreateContinuationAsync`, `CreateChainAsync`, `CreateBatchAsync`, `GetBatchAsync`, `RemoveExpiredBatchesAsync`, `CreateJobsAsync`, `GetJobResultAsync`;
  - throttling: `SetConcurrencyKeyMaxAsync`, `SetRateLimitAsync`, `GetThrottlesAsync`, `GetThrottleKeysAsync`;
  - tags, logs and progress: `AddJobTagAsync`, `GetTagSummariesAsync`, `AppendJobLogAsync`, `GetJobLogAsync`, `SetJobProgressAsync`;
  - alerts: `PublishNotificationRulesAsync`, `GetNotificationRulesAsync`, `EvaluateNotificationRuleAsync`, `HoldNotificationLeaseAsync`, `ReleaseNotificationLeaseAsync`, `GetNotificationLeaseAsync`, `CreateNotificationDigestsAsync`, `GetDueNotificationDeliveriesAsync`, `UpdateNotificationDeliveryAsync`, `GetLatestNotificationDeliveriesAsync`, `RequestNotificationTestAsync`;
  - the dashboard: `CreateApiKeyAsync`, `FindApiKeyAsync`, `FindApiKeyByNameAsync`, `GetApiKeyPageAsync`, `RevokeApiKeyAsync`, `RecordLaunchAsync`, `GetLaunchesAsync`, `GetQueuesAsync`, `GetRecurringJobAsync`, `GetLastOutcomesAsync`;
  - nodes: `RecordNodeStoppedAsync`, `GetSeenNodePageAsync`, `GetLatestHeartbeatAsync`, `WriteNodeSampleAsync`, `GetNodeSamplesAsync`, `RemoveNodeSamplesAsync`.
- **Compatibility checks:** every release from 1.0.0 on is checked against the previous one. The checks cover the public API of every package, every SQL store's schema, the Redis key layout, the configuration keys and the dashboard's JSON API. The dashboard's auth behaviour is covered by its own tests, not compared with the previous release. The checks also run jobs that the previous release wrote, on every store that keeps jobs.

### Changed

- **Namespaces follow folders in every package.** Types an application names outside setup live in feature namespaces: the dashboard's auth types in `Bellhop.Dashboard.Security` (`DashboardPermission`, `DashboardBasicAuthOptions`, `DashboardBasicAuthUser`, `DashboardPasswordHash`) and its convention builder in `Bellhop.Dashboard.Endpoints`; each SQL store's `BellhopSchema` in `Bellhop.<Store>.Schema`; the conformance suites in `Bellhop.Storage.Conformance.Jobs`, `.Batches`, `.Recurring`, `.Notifications` and `.Operations`. Registration extensions and store options keep their namespaces. Logger categories follow their types (for example `Bellhop.Redis.Storage.RedisJobStore`); a filter on `Bellhop` or a package prefix still matches them.
- **The store contract, since the preview builds.** A store written against the preview's source must change these members. The conformance suite checks each of them:
  - `PromoteDueJobsAsync` takes a look-ahead and returns a `JobPromotion`. Its `NextDueIn` paces the next promotion to the next due job; `PromotionConformance` checks it.
  - `EndRunAsync` replaces `MarkJobSucceededAsync`, `MarkJobSucceededWithResultAsync`, `MarkJobFailedAsync`, `MarkJobCancelledAsync` and `ReleaseJobAsync`. It takes a `RunOutcome` and answers the state the job was left in with the continuations it resolved (`RunEnded?`). When the job's cancellation was requested, the store itself ends a retry, a timeout or a hand-back as Cancelled; it no longer refuses them for the node to call again. `ClaimConformance` checks this.
  - `GetQueueDepthsAsync` is removed; the queue-depth gauge pages through `GetQueuesAsync`, whose depths are the same count.
  - `GetLastOutcomeAsync` is removed; `GetLastOutcomesAsync` reads one name or many. `IRecurringJobManager.GetLastOutcomeAsync` is unchanged.
  - `GetOccurrencesAsync` takes the most occurrences to read and returns the latest ones, newest first, each with its job's state and latest attempt (`RecurringOccurrenceRun`). In 1.0.0-rc.1 that read was `GetLatestOccurrencesAsync`, and `GetSamplesOfNodesAsync` is now `GetNodeSamplesAsync`. The unlimited reads that had those names, `GetApiKeysAsync` and `GetNotificationDeliveriesAsync` are removed: Bellhop never called them.
  - `GetRecurringJobsAsync` takes the name to start after and the most jobs to read, null for all, and replaces `GetRecurringJobPageAsync`. With no limit it still has to work before the store is migrated.
  - `AddRecurringJobAsync` is removed: `WriteRecurringJobAsync` with `RecurringJobWrite.Add(job)` adds a job, and answers it as stored. `RecurringJobWrite.Read` is null for an add.
  - `ExpireApiKeysAsync` is removed: a key is expired once its expiry has passed, which `ApiKeyInfo.StateAt` tells. `RevokeApiKeyAsync` takes the time to judge the expiry by, and stores a key past it as Expired. The debug log of a refused key past its expiry now says it is expired.
  - `HoldNotificationLeaseAsync` replaces `TakeNotificationLeaseAsync` and `RenewNotificationLeaseAsync`: it extends the lease the node has, or takes it when it is free.
  - `CreateJobAsync` takes the application's transaction, or null, and replaces `CreateJobInTransactionAsync`. A store without `StoreCapabilities.TransactionalEnqueue` throws `NotSupportedException` for one.
  - Every create throws `DuplicateJobException`, storing nothing, when a job under `DuplicatePolicy.Error` finds its key held. `CreateJobAsync` and `CreateContinuationAsync` answered `Duplicate`; `CreateChainAsync` and `CreateBatchAsync` answered with lists that ended at that job. `BatchCreation.BatchId` and `State` are never null.
  - `CreateNotificationDeliveryAsync` and `CreateRuleNotificationDeliveryAsync` are removed with `NewNotificationDelivery` and `NotificationFiring`: Bellhop creates a rule's deliveries only through `EvaluateNotificationRuleAsync`, whose documentation now holds the cooldown rules.
  - `RecordHeartbeatAsync` also removes the records of the namespace's nodes whose latest heartbeat is more than 31 days old; `NodeSampleConformance` checks it.
  - `ClaimJobByIdAsync` returns a `JobClaimById` instead of a `ClaimedJob?`.
  - `RecoverExpiredLeasesAsync` returns a `LeaseRecovery` instead of a list of jobs.
  - `RemoveExpiredJobsAsync` takes the calling node and returns a `JobRemoval`.
  - `DeleteJobAsync` takes the calling node and returns a `JobDeletion?`.
- **`BellhopSchema.GetScript` no longer takes a provider.** Each SQL store's package has its own `BellhopSchema`, so the argument had one possible value. Drop it: `BellhopSchema.GetScript(fromVersion: 0, schema: "bellhop")`. The constants `BellhopSchema.Postgres`, `BellhopSchema.SqlServer` and `BellhopSchema.Sqlite` are removed.
- **A run's outcome write can outlast its lease once.** When the write of a run's outcome is still failing as the lease runs out, for example because the store's own retries after SQL Server deadlocks used up the lease, the worker renews the lease once, if the store still holds the job under the run's claim (event 2019, `JobCompletionLeaseRenewed`), and tries the write until that lease runs out too. Event 2033 (`JobCompletionAbandoned`) now names why the write was given up.
- **On PostgreSQL, a role that owns its schema migrates without `CREATE` on the database.** PostgreSQL checks that privilege for `CREATE SCHEMA IF NOT EXISTS` even when the schema exists, so in 1.0.0-rc.1 a node, or the script from `BellhopSchema.GetScript`, failed with 42501 on a schema a DBA had created for the nodes' role. The first migration now creates the schema only when it is missing. [The PostgreSQL store](docs/stores/postgresql.md#schema-migration-and-permissions) describes the setup.
- **Each target of a package depends on its own .NET's libraries.** The net10.0 build keeps the 10.0 releases (Microsoft.Extensions, EF Core and Microsoft.Bcl.Cryptography 10.0.16, Npgsql 10.0.4), so a .NET 10 application is not moved onto .NET 11 libraries. The net11.0 build now asks for the 11.0 releases: Microsoft.Extensions, EF Core (`Bellhop.EntityFrameworkCore`), Microsoft.Data.Sqlite (`Bellhop.Sqlite`) and Microsoft.Bcl.Cryptography (`Bellhop.SqlServer`) 11.0.1, and Npgsql 11.0.0 (`Bellhop.PostgreSql`). Other dependencies move to their latest releases: StackExchange.Redis 3.6.0 (`Bellhop.Redis`), xUnit v3 4.0.4 (`Bellhop.Storage.Conformance`) and Microsoft.Extensions.TimeProvider.Testing 11.1.0 (`Bellhop.Testing`, `Bellhop.Storage.Conformance`).
- **On SQL Server, a node stalled inside a write no longer holds up the other nodes.** With READ_COMMITTED_SNAPSHOT off, a node paused in the middle of a job's success write, for example by a long GC pause or a frozen VM, kept its locks. The other nodes' lease recovery, claims, recurring triggers, promotion and retention then waited on those locks until their commands timed out. The store's statements now seek only the rows they need, so only the stalled job's own rows wait. A claim at a queue's or concurrency key's limit counts a job whose finishing write is still open as already finished.

### Removed

- **Redis notifications for the SQL stores:** `UseRedisNotifications` and `RedisNotificationOptions`, which were in 1.0.0-rc.1, with log events 4330 and 4331. Delete the call: SQL Server and SQLite nodes find new work at their next poll, so lower `PollInterval` if jobs must start sooner. PostgreSQL and Redis nodes are still woken when work arrives.

### Fixed

- **On SQL Server, the jobs that a recurring job's start cancels or supersedes are recorded at the time of that start.** Their history showed a slightly later time than the job that replaced them.
- **PostgreSQL, SQL Server and SQLite no longer keep a record of every worker process that ever started.** A node has a new id at each start, and its record in the `nodes` table was never deleted, so the table grew with every restart and deploy. A worker's heartbeat now removes its namespace's records whose last heartbeat is more than 31 days old, up to 500 at a time, as the Redis store already did. The first heartbeats after an upgrade work off what has built up. No migration is needed.
- **On Redis, the dashboard's no-worker banner says when the last worker was seen.** One minute after the last worker's heartbeat (`StaleNodeAge`), the banner appeared and said that no worker had ever connected. It now appears after `NodeLostAfter` (5 minutes by default), as on the other stores, with the time the last worker was seen. `NodeSampleConformance` checks that `GetLatestHeartbeatAsync` answers however long ago the heartbeat was.

### Security

- **The packages ask for the .NET 10.0.16 libraries, which fix CVE-2026-128145, a .NET denial of service.** The Microsoft.Extensions, ASP.NET Core and EF Core dependencies move from 10.0.15 to 10.0.16. `Bellhop.SqlServer` also declares `Microsoft.Bcl.Cryptography` 10.0.16, because Microsoft.Data.SqlClient 8.0.0 asks only for 10.0.15. The runtime is patched separately: run on .NET 10.0.16 or 11.0.1 or later.

### Known limitations

- **The Redis store keeps one store-wide hash tag.** A Redis Cluster gives it failover, not write scaling. Every key shares one hash slot so that every transition stays one Cluster-safe script. Sharding by queue was deferred until after 1.0.
- **Some Redis indexes are not backfilled.** They came within layout version 1, after the keys they list, and the store does not fill them in for data an earlier build wrote in place. A store written only by released versions never lacks them, since Bellhop.Redis was first released with them. On a store that a pre-release build wrote, these keys show the gap, as [the key layout](docs/redis-key-layout.md) says for each:
  - the API keys by dashboard;
  - the throttle keys' holders and waiting jobs;
  - the recurring jobs' occurrences by id;
  - each node's samples;
  - a parent's children.

[1.0.0]: https://github.com/Dotfinity/bellhop/releases/tag/v1.0.0
