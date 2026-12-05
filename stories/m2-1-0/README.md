# M2 — 1.0

M2 delivers 1.0 as hosting REQ-36 describes it: continuations, chains and batches, concurrency keys and throttling, tags, captured logs and progress, HTTP jobs and notifications, EF Core enqueue, analyzers, the store conformance suite, the SQL Server, SQLite and Redis stores on Tier 1 servers, the full dashboard (API keys, basic auth, roles, launch page and the remaining pages), the 1.0 documentation and the benchmark.

Done means every M2 story is done (ST-064 waits on the TECH-130 open question), every store passes the conformance suite, ST-076 has checked the release, and ST-077 has run 1.0 end to end on every store with deliberate failures and recorded the result.

## Stories

Generated from each story's `Status:` line; run `stories.py index` after changing one.

<!-- refiner-stories:begin stories -->
| # | Story | Depends on | Wave | Status |
|---|---|---|---|---|
| 38 | [ST-038 Continue jobs after their parent, and chain them](../completed/m2-1-0/038-continuations-and-chains.md) | ST-030, ST-037 | 25 | done (2026-11-21) |
| 39 | [ST-039 Group jobs into batches with batch continuations](../completed/m2-1-0/039-batches.md) | ST-038 | 26 | done (2026-11-21) |
| 40 | [ST-040 Enqueue in bulk, store job results and wait for completion](../completed/m2-1-0/040-bulk-results-and-waiting.md) | ST-030, ST-037 | 25 | done (2026-11-21) |
| 41 | [ST-041 Enqueue inside the application's database transaction](../completed/m2-1-0/041-transactional-enqueue.md) | ST-030, ST-037 | 25 | done (2026-11-21) |
| 42 | [ST-042 Throttle claims with concurrency keys, rate limits, LongRunning limits and weighted queues](../completed/m2-1-0/042-throttling.md) | ST-030, ST-037 | 25 | done (2026-11-21) |
| 43 | [ST-043 Run continuations, unique keys and concurrency keys inline](../completed/m2-1-0/043-inline-continuations-and-keys.md) | ST-038, ST-042, ST-039 | 27 | done (2026-11-21) |
| 44 | [ST-044 Tag jobs and carry correlation ids](../completed/m2-1-0/044-tags-and-correlation.md) | ST-038, ST-033, ST-039, ST-043 | 28 | done (2026-11-21) |
| 45 | [ST-045 Capture job logs and progress, and mask sensitive values](../completed/m2-1-0/045-log-capture-and-progress.md) | ST-044 | 29 | done (2026-12-02) |
| 46 | [ST-046 Share one store between applications with namespaces](../completed/m2-1-0/046-namespaces.md) | ST-030, ST-037 | 25 | done (2026-11-30) |
| 47 | [ST-047 Define recurring jobs in configuration and limit them to a validity window](../completed/m2-1-0/047-recurring-configuration-and-windows.md) | ST-030, ST-037 | 25 | done (2026-11-21) |
| 48 | [ST-048 Run HTTP jobs and guard outbound calls](../completed/m2-1-0/048-http-jobs.md) | ST-030, ST-033, ST-038 | 26 | done (2026-11-21) |
| 49 | [ST-049 Load alert rules and hold the notification lease on alerts nodes](../completed/m2-1-0/049-alerts-lease.md) | ST-030, ST-032, ST-037 | 25 | done (2026-11-21) |
| 50 | [ST-050 Send alerts through webhook, Slack, Teams and ILogger channels](../completed/m2-1-0/050-alert-channels.md) | ST-049, ST-048 | 27 | done (2026-11-21) |
| 51 | [ST-051 Alert on dead letters at most once per cooldown, with digests](../completed/m2-1-0/051-alert-cooldowns.md) | ST-050 | 28 | done (2026-12-02) |
| 52 | [ST-052 Alert on failures, failure rates, late recurring jobs, lost nodes, deep queues and waiting throttles](../completed/m2-1-0/052-alert-events.md) | ST-051, ST-042 | 29 | done (2026-12-02) |
| 53 | [ST-053 Ship Roslyn analyzers for job names, handlers, payloads and cron literals](../completed/m2-1-0/053-analyzers.md) | ST-003, ST-012, ST-037 | 25 | done (2026-11-21) |
| 54 | [ST-054 Publish the store conformance suite](../completed/m2-1-0/054-conformance-suite.md) | ST-039, ST-040, ST-041, ST-043, ST-045, ST-046, ST-047, ST-052 | 30 | done (2026-12-02) |
| 55 | [ST-055 Store jobs in SQL Server](../completed/m2-1-0/055-sqlserver-store.md) | ST-054 | 31 | done (2026-12-02) |
| 56 | [ST-056 Store jobs in SQLite for a single node](../completed/m2-1-0/056-sqlite-store.md) | ST-054 | 31 | done (2026-12-02) |
| 57 | [ST-057 Connect the Redis store and lay out its data model and scripts](../completed/m2-1-0/057-redis-store-model.md) | ST-054 | 31 | done (2026-12-02) |
| 58 | [ST-058 Run the job lifecycle on Redis with one script per transition](../completed/m2-1-0/058-redis-job-scripts.md) | ST-057 | 32 | done (2026-12-02) |
| 59 | [ST-059 Detect the Redis server and disclose its durability](../completed/m2-1-0/059-redis-server-detection.md) | ST-058 | 33 | done (2026-12-02) |
| 60 | [ST-060 Detect a Redis flush or reset and pause while reconciling](../completed/m2-1-0/060-redis-reset-detection.md) | ST-059 | 34 | done (2026-12-02) |
| 61 | [ST-061 Keep runs, unique keys and the reset record consistent across a Redis reset](../completed/m2-1-0/061-redis-reset-recovery.md) | ST-060, ST-034 | 35 | done (2026-12-03) |
| 62 | [ST-062 Prove the Redis store on Tier 1 servers and topologies](../completed/m2-1-0/062-redis-tier-1.md) | ST-061 | 36 | done (2026-12-03) |
| 63 | [ST-063 Wake SQL-store nodes through Redis notifications](../completed/m2-1-0/063-redis-hybrid-notifications.md) | ST-058, ST-055 | 33 | done (2026-12-02) |
| 64 | [ST-064 Shard the Redis store by queue on a Cluster](064-redis-shard-by-queue.md) | ST-061, ST-062 | 37 | deferred until after 1.0 (owner, 2026-12-04) |
| 65 | [ST-065 Grant dashboard permissions by role or claim](../completed/m2-1-0/065-dashboard-roles.md) | ST-031, ST-037 | 25 | done (2026-11-21) |
| 66 | [ST-066 Authenticate scripts with dashboard API keys](../completed/m2-1-0/066-dashboard-api-keys.md) | ST-034, ST-055, ST-056, ST-062 | 37 | done (2026-12-03) |
| 67 | [ST-067 Sign in to the dashboard with basic authentication](../completed/m2-1-0/067-dashboard-basic-auth.md) | ST-066 | 38 | done (2026-12-04) |
| 68 | [ST-068 Launch jobs from the dashboard](../completed/m2-1-0/068-dashboard-launch.md) | ST-048, ST-066, ST-055, ST-056, ST-062 | 38 | done (2026-12-03) |
| 69 | [ST-069 Stream job logs and progress, and show job relationships](../completed/m2-1-0/069-dashboard-job-logs-and-graph.md) | ST-045, ST-039 | 30 | done (2026-12-02) |
| 70 | [ST-070 Show the tags and throttles pages](../completed/m2-1-0/070-dashboard-tags-and-throttles.md) | ST-044, ST-042, ST-068, ST-055, ST-056, ST-062 | 39 | done (2026-12-04) |
| 71 | [ST-071 Sample node metrics and show the nodes page](../completed/m2-1-0/071-dashboard-nodes.md) | ST-034, ST-055, ST-056, ST-062 | 37 | done (2026-12-03) |
| 72 | [ST-072 Build and review recurring schedules in the dashboard](../completed/m2-1-0/072-dashboard-recurring-builder.md) | ST-047, ST-034, ST-068, ST-055, ST-056, ST-062 | 39 | done (2026-12-03) |
| 73 | [ST-073 Publish the 1.0 option reference, guides and samples](../completed/m2-1-0/073-docs-1-0.md) | ST-035, ST-041, ST-044, ST-055, ST-061, ST-062 | 37 | done (2026-12-03) |
| 74 | [ST-074 Benchmark enqueue, scheduling, throughput and cron punctuality](../completed/m2-1-0/074-benchmarks.md) | ST-055, ST-062 | 37 | done (2026-12-03) |
| 75 | [ST-075 Prove every cleanup and dashboard query is indexed and paged](../completed/m2-1-0/075-query-plans.md) | ST-055, ST-056, ST-062, ST-068, ST-069, ST-070, ST-071, ST-072 | 40 | done (2026-12-04) |
| 76 | [ST-076 Prepare the 1.0 release: API compatibility, upgrades, changelog and package audit](../completed/m2-1-0/076-release-1-0.md) | ST-052, ST-053, ST-063, ST-065, ST-067, ST-073, ST-074, ST-075, ST-101 | 41 | done (2026-12-04) |
| 77 | [ST-077 Accept M2: run 1.0 end to end on every store](../completed/m2-1-0/077-m2-acceptance.md) | ST-076 | 42 | done (2026-12-04) |
| 94 | [ST-094 Make the gate pass on a correct tree: fix the tests that fail intermittently](../completed/m2-1-0/094-flaky-tests.md) | ST-043 | 28 | done (2026-11-29) |
| 95 | [ST-095 Stop Bellhop.Tests freezing under the gate's load, when tests hold pool threads](../completed/m2-1-0/095-thread-pool-freeze.md) | ST-094 | 28 | done (2026-11-30) |
| 96 | [ST-096 Make the core tests independent of the tests running beside them](../completed/m2-1-0/096-cross-test-flakes.md) | ST-095 | 31 | done (2026-12-02) |
| 97 | [ST-097 Send one end call when a run whose lease was lost finishes](../completed/m2-1-0/097-detached-run-end-call.md) | ST-061 | 36 | done (2026-12-03) |
| 98 | [ST-098 Stop counting a fast schedule's on-time instants as missed](../completed/m2-1-0/098-recurring-misfire-fast-schedules.md) | ST-026, ST-074 | 38 | done (2026-12-03) |
| 99 | [ST-099 Keep the claim's cost flat as the backlog grows](../completed/m2-1-0/099-claim-cost-with-backlog.md) | ST-074 | 38 | done (2026-12-03) |
| 100 | [ST-100 Start a scheduled job close to its due time when notifications are on](../completed/m2-1-0/100-promotion-latency.md) | ST-007, ST-074 | 38 | done (2026-12-03) |
| 101 | [ST-101 Fix the Redis reset tests and the SQL Server clock checks that fail intermittently](../completed/m2-1-0/101-reset-and-clock-flakes.md) | ST-060, ST-061 | 40 | done (2026-12-04) |
| 102 | [ST-102 Fix the two Redis tests that still fail under the gate's load](../completed/m2-1-0/102-redis-gate-flakes.md) | ST-101 | 41 | done (2026-12-04) |
| 103 | [ST-103 Prepare 1.0.0-rc.1 for the public release](../completed/m2-1-0/103-release-candidate.md) | ST-076 | 42 | done (2026-12-04) |
| 104 | [ST-104 Stop concurrent job successes on SQL Server from deadlocking until their runs are lost](../completed/m2-1-0/104-sqlserver-success-deadlocks.md) | ST-055, ST-077 | 43 | done (2026-12-04) |
| 105 | [ST-105 Keep a node stalled inside a SQL Server write from blocking every other node](../completed/m2-1-0/105-sqlserver-stalled-node-blocks-store.md) | ST-055, ST-077, ST-104 | 44 | done (2026-12-05) |
| 106 | [ST-106 Give the dashboard package and its tests feature folders](../completed/m2-1-0/106-dashboard-folders.md) | ST-103 | 45 | done (2026-12-05) |
| 107 | [ST-107 Group the store conformance suite's base classes by area](../completed/m2-1-0/107-conformance-folders.md) | ST-103 | 45 | done (2026-12-05) |
| 108 | [ST-108 Give the packaging, acceptance and testing-package tests feature folders](../completed/m2-1-0/108-tooling-tests-folders.md) | ST-103 | 45 | done (2026-12-05) |
| 109 | [ST-109 Give the Redis store and its tests feature folders](../completed/m2-1-0/109-redis-folders.md) | ST-106, ST-107, ST-108 | 46 | done (2026-12-05) |
| 110 | [ST-110 Give the PostgreSQL store and its tests feature folders](../completed/m2-1-0/110-postgresql-folders.md) | ST-106, ST-107, ST-108 | 46 | done (2026-12-05) |
| 111 | [ST-111 Give the SQL Server and SQLite stores and their tests feature folders](../completed/m2-1-0/111-sqlserver-sqlite-folders.md) | ST-106, ST-107, ST-108 | 46 | done (2026-12-05) |
| 112 | [ST-112 Record the namespace changes and move the release baseline](../completed/m2-1-0/112-folders-close-out.md) | ST-106, ST-107, ST-108, ST-109, ST-110, ST-111 | 47 | done (2026-12-05) |
<!-- refiner-stories:end stories -->
