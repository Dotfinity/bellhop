# M1 — Core preview

M1 delivers the core preview that hosting REQ-36 describes: the job model and IJobClient, the in-memory and PostgreSQL stores, fire-and-forget, delayed and recurring jobs, retries and dead letters, leases and recovery, OpenTelemetry, the health check, Bellhop.Testing and the first dashboard pages. By the owner's decisions of 2026-11-10 it also builds unique keys (FEAT-103) and the queue and maintenance pauses, because M1 items depend on them.

Done means every M1 story is done, every M1 behaviour passes on both the in-memory store and PostgreSQL, and ST-037 has run the preview end to end on real infrastructure with deliberate failures and recorded the result.

## Stories

Generated from each story's `Status:` line; run `stories.py index` after changing one.

<!-- refiner-stories:begin stories -->
| # | Story | Depends on | Wave | Status |
|---|---|---|---|---|
| 1 | [ST-001 Set up the repository, packages and CI gates](../completed/m1-core-preview/001-repository-and-ci.md) | – | 1 | done (2026-11-10) |
| 2 | [ST-002 Define jobs, handlers and their payload contract](../completed/m1-core-preview/002-job-contracts.md) | ST-001 | 2 | done (2026-11-10) |
| 3 | [ST-003 Evaluate cron and interval schedules in UTC or a local time zone](../completed/m1-core-preview/003-schedules.md) | ST-002 | 3 | done (2026-11-10) |
| 4 | [ST-004 Define the job store contract and the in-memory store](../completed/m1-core-preview/004-store-contract.md) | ST-002 | 3 | done (2026-11-10) |
| 5 | [ST-005 Register Bellhop with AddBellhop, AddClient and AddWorker](../completed/m1-core-preview/005-host-registration.md) | ST-004, ST-003 | 4 | done (2026-11-10) |
| 6 | [ST-006 Start a node: option validation, schema checks and the startup summary](../completed/m1-core-preview/006-node-startup.md) | ST-005 | 5 | done (2026-11-10) |
| 7 | [ST-007 Enqueue and schedule jobs](../completed/m1-core-preview/007-enqueue-and-schedule.md) | ST-006 | 6 | done (2026-11-10) |
| 8 | [ST-008 Claim and run jobs on a worker](../completed/m1-core-preview/008-claim-and-run.md) | ST-007 | 7 | done (2026-11-10) |
| 9 | [ST-009 Order claims by queue and priority, and pause queues or all processing](../completed/m1-core-preview/009-queues-and-pauses.md) | ST-008 | 8 | done (2026-11-10) |
| 10 | [ST-010 Hook into execution: middleware, parameters and job events](../completed/m1-core-preview/010-execution-pipeline.md) | ST-008 | 8 | done (2026-11-10) |
| 11 | [ST-011 Retry failing jobs and dead-letter them](../completed/m1-core-preview/011-retries-and-dead-letters.md) | ST-008, ST-010 | 9 | done (2026-11-10) |
| 12 | [ST-012 Track worker nodes and mark jobs no worker can handle as unroutable](../completed/m1-core-preview/012-worker-nodes-and-unroutable.md) | ST-008 | 8 | done (2026-11-10) |
| 13 | [ST-013 Renew leases and recover jobs from lost nodes](../completed/m1-core-preview/013-leases-and-recovery.md) | ST-011, ST-012, ST-009 | 10 | done (2026-11-13) |
| 14 | [ST-014 Time out handlers that run too long](../completed/m1-core-preview/014-timeouts.md) | ST-013 | 11 | done (2026-11-13) |
| 15 | [ST-015 Report node health](../completed/m1-core-preview/015-health-check.md) | ST-011, ST-012 | 10 | done (2026-11-11) |
| 16 | [ST-016 Survive store outages, migration races and clock skew](../completed/m1-core-preview/016-startup-resilience.md) | ST-006, ST-015 | 11 | done (2026-11-13) |
| 17 | [ST-017 Shut down gracefully and hand unfinished jobs to other nodes](../completed/m1-core-preview/017-graceful-shutdown.md) | ST-014, ST-016 | 12 | done (2026-11-13) |
| 18 | [ST-018 Cancel jobs, including running ones](../completed/m1-core-preview/018-cancellation.md) | ST-017 | 13 | done (2026-11-14) |
| 19 | [ST-019 Enforce unique keys](../completed/m1-core-preview/019-uniqueness.md) | ST-008, ST-018 | 14 | done (2026-11-14) |
| 20 | [ST-020 Requeue and delete jobs](../completed/m1-core-preview/020-requeue-and-delete.md) | ST-018, ST-019 | 15 | done (2026-11-20) |
| 21 | [ST-021 Clean up finished jobs after their retention](../completed/m1-core-preview/021-retention-cleanup.md) | ST-020 | 16 | done (2026-11-20) |
| 22 | [ST-022 Declare recurring jobs in code and reconcile them across nodes](../completed/m1-core-preview/022-recurring-definitions.md) | ST-003, ST-006, ST-012 | 9 | done (2026-11-11) |
| 23 | [ST-023 Manage recurring jobs at runtime](../completed/m1-core-preview/023-recurring-management.md) | ST-022 | 10 | done (2026-11-13) |
| 24 | [ST-024 Start recurring occurrences under each overlap policy](../completed/m1-core-preview/024-recurring-overlap.md) | ST-023, ST-018, ST-019 | 15 | done (2026-11-20) |
| 25 | [ST-025 Skip waiting occurrences when a recurring job stops, and record each outcome](../completed/m1-core-preview/025-recurring-overlap-outcomes.md) | ST-024, ST-018 | 16 | done (2026-11-20) |
| 26 | [ST-026 Trigger recurring jobs on schedule, once across nodes, with misfire handling](../completed/m1-core-preview/026-recurring-trigger.md) | ST-025, ST-009, ST-010, ST-021 | 17 | done (2026-11-20) |
| 27 | [ST-027 Test jobs with Bellhop.Testing and inline execution](../completed/m1-core-preview/027-testing-harness.md) | ST-021, ST-026 | 18 | done (2026-11-20) |
| 28 | [ST-028 Emit OpenTelemetry traces and metrics](../completed/m1-core-preview/028-tracing-and-metrics.md) | ST-010, ST-014, ST-018, ST-026, ST-021 | 18 | done (2026-11-20) |
| 29 | [ST-029 Create and migrate the PostgreSQL schema](../completed/m1-core-preview/029-postgres-schema.md) | ST-016 | 12 | done (2026-11-14) |
| 30 | [ST-030 Run jobs and recurring jobs on PostgreSQL](../completed/m1-core-preview/030-postgres-jobs.md) | ST-029, ST-021, ST-026, ST-027 | 19 | done (2026-11-21) |
| 31 | [ST-031 Mount the dashboard and protect it](../completed/m1-core-preview/031-dashboard-access.md) | ST-006 | 6 | done (2026-11-10) |
| 32 | [ST-032 Build the dashboard shell, overview page and live updates](../completed/m1-core-preview/032-dashboard-shell.md) | ST-031, ST-015, ST-030 | 20 | done (2026-11-21) |
| 33 | [ST-033 Browse jobs on the jobs list and job detail pages](../completed/m1-core-preview/033-dashboard-jobs.md) | ST-032 | 21 | done (2026-11-21) |
| 34 | [ST-034 Operate recurring jobs, dead letters and queues from the dashboard](../completed/m1-core-preview/034-dashboard-operate.md) | ST-033 | 22 | done (2026-11-21) |
| 35 | [ST-035 Write the getting-started, concepts and recipe docs with compiled snippets](../completed/m1-core-preview/035-docs-core-preview.md) | ST-028, ST-034 | 23 | done (2026-11-21) |
| 36 | [ST-036 Measure idle cost, memory, recurring scale and static state](../completed/m1-core-preview/036-core-qualities.md) | ST-030 | 20 | done (2026-11-21) |
| 37 | [ST-037 Accept M1: run the core preview end to end on real infrastructure](../completed/m1-core-preview/037-m1-acceptance.md) | ST-035, ST-036 | 24 | done (2026-11-21) |
| 91 | [ST-091 Log a node that found the schema migrated as found, not as a migration from version 0 to 0](../completed/m1-core-preview/091-migration-wait-log.md) | ST-016, ST-029 | 13 | done (2026-12-01) |
| 92 | [ST-092 Make the getting-started page completable from `dotnet new web`](../completed/m1-core-preview/092-getting-started-from-new-web.md) | ST-035 | 24 | done (2026-11-21) |
| 93 | [ST-093 Stop a node that the host stops twice, or disposes while it stops, without an ObjectDisposedException](../completed/m1-core-preview/093-node-shutdown-dispose-race.md) | ST-035 | 24 | done (2026-11-21) |
<!-- refiner-stories:end stories -->
