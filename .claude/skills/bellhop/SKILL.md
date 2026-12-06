---
name: bellhop
description: Use when writing, reviewing or debugging .NET application code that uses Bellhop, the background job library (NuGet packages Bellhop, Bellhop.PostgreSql, Bellhop.SqlServer, Bellhop.Sqlite, Bellhop.Redis, Bellhop.Dashboard, Bellhop.EntityFrameworkCore, Bellhop.Testing). Triggers on AddBellhop, IJobClient, IJob, IJobHandler, JobContext, MapBellhopDashboard, BellhopTestHarness, BELLHOP001-005 diagnostics, or a request to add background, delayed, scheduled or recurring (cron) jobs, retries, batches or continuations to an app that references Bellhop. Also use when migrating an app from Hangfire to Bellhop.
---

# Bellhop

Bellhop runs background jobs for .NET applications: fire-and-forget, delayed and recurring jobs,
continuations, chains and batches, kept in a store (PostgreSQL, SQL Server, SQLite, Redis or
in-memory) and run by worker nodes that claim them under leases. A job is a record of data; a
handler is a class built by dependency injection for each run.

This skill is for code that **uses** the packages. To change Bellhop itself, follow the
repository's `CLAUDE.md` instead.

Bellhop is new (1.0.0-rc.1). Do not guess its API from Hangfire, Quartz or memory: the names and
defaults differ. Use what is written here and in `references/`, and when something is not covered,
read the docs page named under [Where to read more](#where-to-read-more) before writing code.

## Packages

All packages share one version and target net10.0 and net11.0. While the version is a release
candidate, install with `--prerelease`. A store or add-on package brings the core with it.

| Package | Install it for |
|---|---|
| `Bellhop` | The core: client, worker, in-memory store, analyzers. Rarely installed alone. |
| `Bellhop.PostgreSql` | `UsePostgres(connectionString)`. The default choice. |
| `Bellhop.SqlServer` | `UseSqlServer(connectionString)`: SQL Server 2019+, Azure SQL. |
| `Bellhop.Sqlite` | `UseSqlite(connectionString)`: development and small single-node apps. |
| `Bellhop.Redis` | `UseRedis(...)` as the store, or `UseRedisNotifications(...)` next to a SQL store. |
| `Bellhop.Dashboard` | `app.MapBellhopDashboard("/jobs")`: UI and JSON API. |
| `Bellhop.EntityFrameworkCore` | `dbContext.EnqueueAsync(job)` inside the context's transaction. |
| `Bellhop.Testing` | `BellhopTestHarness` and `UseInlineExecution()` for tests. |

## The minimal application

```bash
dotnet add package Bellhop.PostgreSql --prerelease
dotnet add package Bellhop.Dashboard --prerelease
```

Registration. `AddWorker` runs jobs in this process and also provides `IJobClient`:

```csharp
using Bellhop;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddBellhop(bellhop =>
{
    bellhop.UsePostgres(builder.Configuration.GetConnectionString("Default")!);
    bellhop.AddJobsFromAssemblyContaining<Program>();
    bellhop.AddWorker();                    // run jobs in this process; also provides IJobClient
});
builder.Services.AddAuthorization(options => options.AddPolicy("Admins", policy => policy.RequireRole("Admins")));

var app = builder.Build();
app.MapBellhopDashboard("/jobs").RequireAuthorization("Admins");
app.Run();
```

A job and its handler:

```csharp
using Bellhop.Attributes;
using Bellhop.Jobs;

[JobName("send-welcome-email")]            // stable identity; renaming the class is safe
public sealed record SendWelcomeEmail(Guid UserId) : IJob;

public sealed class SendWelcomeEmailHandler(IEmailSender email) : IJobHandler<SendWelcomeEmail>
{
    public Task HandleAsync(SendWelcomeEmail job, JobContext ctx, CancellationToken ct)
        => email.SendWelcomeAsync(job.UserId, ct);
}
```

Enqueue now, or schedule for later, from anything that gets `IJobClient` by injection:

```csharp
using Bellhop.Jobs;

public sealed class RegisterUser(IJobClient jobs)
{
    public async Task RegisterAsync(User user)
    {
        await jobs.EnqueueAsync(new SendWelcomeEmail(user.Id));
        await jobs.ScheduleAsync(new SendFollowUpEmail(user.Id), delay: TimeSpan.FromDays(3));
    }
}
```

A recurring job, declared on the job type. It needs a handler like any job:

```csharp
using Bellhop.Attributes;
using Bellhop.Jobs;
using Bellhop.Scheduling;

[JobName("nightly-cleanup")]
[Recurring("nightly-cleanup", "0 3 * * *", TimeMode = TimeMode.Local, TimeZone = "Europe/Sofia", OverlapPolicy = OverlapPolicy.Skip)]
public sealed record NightlyCleanup : IJob;
```

When the web tier must never run jobs, it calls `bellhop.AddClient()` instead of `AddWorker()`, and
a separate worker service calls `bellhop.AddWorker(worker => worker.Queues = ["default", "reports"])`.
Both use the same store, and each registers the job types it enqueues, runs or shows.

## Rules

These are the mistakes an agent makes by default. Check new or changed Bellhop code against each.

**Handlers**

- **Make every handler idempotent.** Delivery is at-least-once: a job runs again after a retry, a
  lost lease or a crashed node, and the first run may still be going. Use an idempotency key in the
  work itself (a payment provider's key, an upsert, a "done" marker in your database). A unique key
  on enqueue prevents a second *job*, not a second *run*.
- **Pass `ct` to every awaited call.** The default timeout is **5 minutes** per attempt. When it
  fires, `ct` is cancelled; a handler that ignores it is abandoned 30 seconds later and keeps
  running unobserved while the job is retried. For longer work set `[Timeout(seconds)]` on the job,
  `EnqueueOptions.Timeout` on the call, or `DefaultJobTimeout` globally.
- **Name the parameters `job`, `ctx`, `ct`**, as the interface does.
- **Throw to fail.** Any exception fails the attempt and it is retried. Throw
  `Bellhop.PermanentJobFailureException` when a retry cannot help; the job is dead-lettered at once.
  Do not catch and swallow: a handler that returns normally has succeeded, also after a cancel.
- **Take time from the injected `TimeProvider`**, never `DateTime.UtcNow`, so tests can drive it.
- Handlers are registered scoped: one instance and one DI scope per run. Inject a `DbContext` directly.

**Job types**

- **Give every job `[JobName("kebab-case-name")]`.** The name is what the store keeps. Without it the
  class name is stored, and renaming the class strands the stored jobs (BELLHOP001). When a name
  must change, keep the old one in `Aliases`.
- **Keep payloads small: ids, not documents.** 64 KB logs a warning; 1 MB (256 KB on Redis) is
  refused. The payload is JSON by System.Text.Json and must round-trip: public settable or
  constructor-bound properties, no cycles, polymorphism only through `[JsonDerivedType]`.
- **Payloads are visible** on the dashboard and in captured logs. Keep secrets out of them, and mark
  personal data `[Sensitive]` so it is masked.
- **Changing a job record is a schema change.** Stored jobs outlive deployments. Adding a property
  with a default is safe; renaming or removing one that a stored job needs is not.
- `[Retry(n)]` counts **attempts including the first**: `[Retry(4)]` is one run and three retries.
  The default is 5 attempts with delays of 10 s, 1 min, 5 min and 30 min.

**Registration**

- One store per application; a second `Use…` call throws. With none, Bellhop uses the in-memory
  store and logs a warning: fine for a demo, wrong for production, as jobs die with the process.
- A node needs `AddWorker()` or `AddClient()` to get `IJobClient`. `IJobClient` throws until the
  host has started, so do not enqueue from `Program.cs` before `app.Run()`; use a recurring job or
  an `IHostedService` that runs after start.
- A job type must be registered on every node that enqueues, runs or displays it, with
  `AddJobsFromAssemblyContaining<T>()` or `AddJob<TJob, THandler>()`. A job no live node can run
  becomes `Unroutable` after 5 minutes.
- In a trimmed or native AOT app, use `AddJob<TJob, THandler>()` for each job instead of assembly
  scanning, and register a source-generated serializer:
  `services.AddSingleton<IJobSerializer>(new SystemTextJsonJobSerializer(MyJsonContext.Default))`.
- Set the host's `HostOptions.ShutdownTimeout` a few seconds above Bellhop's `ShutdownTimeout`
  (30 s), or running jobs are cut off on deploy instead of handed back.

**Enqueueing**

- The client never retries. A call that threw may still have stored the job, so pass
  `EnqueueOptions.UniqueKey` whenever your own retry must not create a duplicate.
- To enqueue only if your database change commits, use transactional enqueue: `EnqueueOptions.Transaction`
  or `dbContext.EnqueueAsync(job)` from `Bellhop.EntityFrameworkCore`, inside an explicit
  `BeginTransactionAsync` (a `TransactionScope` does not count). It works on PostgreSQL, SQL Server
  and SQLite, when the jobs live in the same database. Redis and the in-memory store throw
  `NotSupportedException`. Without it, enqueue *after* the commit and make the handler tolerate a
  missing row.
- Higher `[Priority]` runs first within a queue. A worker drains its `Queues` in the order listed.

**Dashboard and operations**

- Outside Development the app **refuses to start** when the dashboard has no authorization
  requirement, and when it has one but `AddAuthorization` was never called. `RequireAuthorization`
  also needs the app's authentication, or every request gets a 500. Never "fix" a startup failure
  with `.AllowAnonymous()` without the user's say-so.
- Map the Bellhop health check to **readiness**, never liveness, or a database outage restarts every pod.
- SQLite is one node per database file. Redis needs `maxmemory-policy noeviction` and can lose
  acknowledged jobs on failover; prefer a SQL store for work that must not be lost.

## Analyzer diagnostics

The `Bellhop` package ships analyzers. Fix the cause; do not suppress.

| Id | Meaning | Fix |
|---|---|---|
| BELLHOP001 | Job type has no `[JobName]` | Add `[JobName("...")]`. |
| BELLHOP002 | Job type has no handler | Write an `IJobHandler<TJob>`, or delete the job. |
| BELLHOP003 | Handler's job type is not registered | Register it with `AddJob` or scan its assembly. |
| BELLHOP004 | Job payload cannot be serialized | Make the type round-trip through System.Text.Json. |
| BELLHOP005 (error) | Invalid schedule in `[Recurring]` | Fix the cron (5 or 6 fields) or `@every hh:mm:ss`. |

## Where to read more

Read the reference that matches the task before writing code beyond the minimal application:

- [references/api.md](references/api.md): attributes, `JobContext`, results, the whole `IJobClient`,
  `EnqueueOptions`, unique keys, continuations, chains, batches, recurring jobs, throttling,
  middleware and events.
- [references/hosting.md](references/hosting.md): choosing and configuring a store, options,
  dashboard access, health checks, metrics, tracing, logging, shutdown.
- [references/testing.md](references/testing.md): unit-testing a handler, `BellhopTestHarness`,
  inline execution.

The full documentation is in the Bellhop repository under `docs/`, online at
`https://bellhop.dotfinity.eu/<page>/` (the page's path without `.md`; a `README.md` is its folder,
so `stores/README.md` is `https://bellhop.dotfinity.eu/stores/`):

| Page | Read it for |
|---|---|
| `getting-started.md` | The five-minute app, complete with authentication stand-ins |
| `concepts.md` | Guarantees, leases, retries, timeouts, misfires, overlap, time zones |
| `http-jobs.md` | HTTP jobs, the destination allowlist, credentials, stored responses |
| `masking.md` | `[Sensitive]` payload members and where their values are masked |
| `options.md` | Every option with its default and when to change it |
| `health-checks.md` | The readiness check and what it reports |
| `dashboard-access.md` | Dashboard access rules, basic auth, API keys |
| `dashboard.md` | The dashboard's pages, launching jobs, recurring jobs |
| `stores/README.md` | Choosing a store: the four stores side by side |
| `stores/postgresql.md`, `stores/sql-server.md`, `stores/sqlite.md` | Each SQL store's schema, server settings and upgrades |
| `stores/sharing-a-store.md` | Namespaces and what applications on one store share |
| `alerts.md` | Notification rules, channels, cooldowns and delivery |
| `testing.md` | The harness and inline execution in full |
| `migrating-from-hangfire.md` | Each Hangfire call and what it becomes |
| `recipes.md` | Distributed lock, `[Lock]` middleware, mediator bridge, custom `ISchedule` |
| `stores/redis.md` | Redis durability and server requirements |
| `stores/redis-reset.md` | A detected Redis reset: the pause, what may be lost, acknowledging it |
| `prometheus.md`, `event-ids.md`, `diagnostics.md` | Metric names, log event ids, analyzer ids |

Every C# block in those pages is compiled from `docs/snippets/`, so it is safe to copy. Runnable
applications are under `samples/`.
