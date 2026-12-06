# Hosting Bellhop: stores, options, dashboard, observability

## Contents

- [Choosing a store](#choosing-a-store)
- [Store setup](#store-setup)
- [Transactional enqueue](#transactional-enqueue)
- [Options](#options)
- [Node layout](#node-layout)
- [Dashboard](#dashboard)
- [Health checks](#health-checks)
- [Metrics, tracing and logs](#metrics-tracing-and-logs)

## Choosing a store

| Store | Use when | Limits |
|---|---|---|
| PostgreSQL | The default. Any number of nodes. | Database isolation must stay `read committed`. |
| SQL Server | The app is already on SQL Server or Azure SQL. | No push wake-ups: an idle node finds work within `PollInterval` (1 s), or at once with `UseRedisNotifications`. |
| SQLite | Development, a single-node app. | **One node per database file.** No in-memory or read-only connection strings. |
| Redis | Throughput matters more than durability. | Can lose accepted jobs on a crash or failover; no transactional enqueue; 256 KB payloads; server needs `maxmemory-policy noeviction`. Read `docs/stores/redis.md` first. |
| In-memory | Tests and demos. | Jobs die with the process; one process only. |

If the application already has a relational database, put Bellhop in it: that is what makes
transactional enqueue possible. Do not add Redis only for jobs.

## Store setup

```csharp
builder.Services.AddBellhop(bellhop => bellhop
    .UsePostgres(builder.Configuration.GetConnectionString("Default")!, store => store.Schema = "jobs")
    .Configure(options =>
    {
        options.RetentionSucceeded = TimeSpan.FromDays(1);
        options.MaxAttempts = 5;
    })
    .AddWorker(worker =>
    {
        worker.Concurrency = 8;
        worker.Queues = ["critical", "default"];
    }));
```

- `UsePostgres(connectionString, store => store.Schema = "bellhop")`
- `UseSqlServer(connectionString, store => store.Schema = "bellhop")`
- `UseSqlite(connectionString, store => store.TablePrefix = "bellhop")`
- `UseRedis(connectionString)`, `UseRedis(multiplexer)`, or `UseRedis()` to take the
  `IConnectionMultiplexer` from DI; option `KeyPrefix`
- `UseRedisNotifications(...)`: wake-ups only, next to a SQL store

Read the connection string from configuration (user secrets, environment, a secret store), never
a literal in code.

**Schema.** With `AutoMigrate` on (the default), the first node to start creates or upgrades the
schema under a lock; the database user needs the right to create it. On PostgreSQL a schema a DBA
created beforehand (`CREATE SCHEMA bellhop AUTHORIZATION app_role`) is enough: its owner migrates
without `CREATE` on the database. When a DBA applies changes,
set `Bellhop:AutoMigrate` to `false` and hand over the script from
`BellhopSchema.GetScript(BellhopSchema.Postgres, fromVersion)` (namespace `Bellhop.PostgreSql.Schema`,
and likewise for the other SQL stores). Do not write EF Core migrations for Bellhop's tables.

**Sharing a store.** Give each application that shares one store its own
`BellhopOptions.Namespace`, set before its first job is stored; changing it later moves the
application to an empty namespace.

## Transactional enqueue

Stores the job in the application's own transaction, so the job exists if and only if the
transaction commits. PostgreSQL, SQL Server and SQLite only, and only when Bellhop's tables are in
the same database as the transaction.

With EF Core (`Bellhop.EntityFrameworkCore`, `using Bellhop.EntityFrameworkCore;`):

```csharp
await using var transaction = await db.Database.BeginTransactionAsync(ct);
var order = new Order { Id = Guid.NewGuid(), Customer = request.Customer.Trim() };
db.Orders.Add(order);
await db.SaveChangesAsync(ct);
// Written in the context's open transaction: no worker sees the job before the commit, and a rollback, or a
// failure before the commit, leaves neither the order nor the job.
await db.EnqueueAsync(new ShipOrder(order.Id), ct: ct);
await transaction.CommitAsync(ct);
```

Without EF Core, pass the `DbTransaction`: `new EnqueueOptions { Transaction = transaction }`.

- The context needs a current transaction from `BeginTransactionAsync`. With none, or inside a
  `TransactionScope`, the call is refused rather than enqueued outside the transaction.
- `ContinueWithAsync` and `ChainAsync` refuse a transaction.
- No `OnEnqueued` event fires and the job is not counted in `bellhop.jobs.enqueued`, as Bellhop
  cannot see the commit.
- The application's database role needs write access to the Bellhop schema.

## Options

`BellhopOptions` binds from the `Bellhop` configuration section and `BellhopWorkerOptions` from
`Bellhop:Worker`; values set in code win. The defaults are right for most applications: change one
only for a reason. `docs/options.md` lists every option.

| Option | Default | Change it when |
|---|---|---|
| `DefaultJobTimeout` | 5 min | Most jobs legitimately run longer. For one job type use `[Timeout]`. |
| `MaxAttempts`, `RetryDelays` | 5; 10 s, 1 min, 5 min, 30 min | Dependencies recover on another timescale. |
| `LeaseDuration` | 60 s | Rarely. It is how long a crashed node's jobs wait before they run again. |
| `ShutdownTimeout` | 30 s | Jobs need longer to finish on deploy. Keep the host's above it. |
| `RetentionSucceeded` / `RetentionCancelled` / `RetentionDeadLettered` | 7 / 7 / 30 days | The store grows too large, or audits need longer. |
| `Namespace` | default | Two applications share one store. |
| Worker `Concurrency` | 2 × CPU count | Jobs are I/O-bound (raise) or the database is the bottleneck (lower). |
| Worker `Queues` | the `default` queue alone | The app uses more queues. Order is priority unless `QueueWeights` is set. |
| Worker `LongRunningLimit` | none | `[LongRunning]` jobs could take every slot. |

The same in configuration:

```json
{
  "Bellhop": {
    "DefaultJobTimeout": "00:30:00",
    "Worker": {
      "Concurrency": 8,
      "Queues": [ "critical", "default" ]
    }
  }
}
```

## Node layout

- **One process:** `AddWorker()` in the web app. Simplest; jobs share the web app's CPU.
- **Split:** web calls `AddClient()`, a worker service (a generic host) calls `AddWorker(...)`.
  Both register the same store and the job types. The node that serves the dashboard must register
  the job types it displays.
- **Shutdown:** on stop, a worker waits `ShutdownTimeout` for running jobs, then hands the rest back
  to be run again. Set the host's timeout above it:
  `builder.Services.Configure<HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromSeconds(35));`
- Scale by adding worker nodes; they coordinate through the store and need no leader or sticky sessions.

## Dashboard

`app.MapBellhopDashboard("/jobs")` returns a builder; chain the access rule onto it.

Every rule but basic auth relies on the application's own authentication and on
`AddAuthorization`. If the application already signs users in, use that and add nothing. If it has
no authentication at all, either use `.RequireBasicAuth()`, which needs none, or add a scheme
first; with cookies that is:

```csharp
// The cookie's challenge sends a signed-out visitor of the dashboard to the LoginPath.
services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
    .AddCookie(options => options.LoginPath = SignInPath);
```

(`using Microsoft.AspNetCore.Authentication.Cookies;`. `SignInPath` is the application's sign-in
page, which the application must provide; `docs/getting-started.md` has a Development-only
stand-in.) A minimal-hosting `WebApplication` adds the authentication and authorization middleware
itself once these services are registered.

Use the application's policies, one for viewing and one for operating:

```csharp
builder.Services.AddAuthorization(options =>
{
    options.AddPolicy("JobsViewers", policy => policy.RequireRole("Support", "Admins"));
    options.AddPolicy("JobsOperators", policy => policy.RequireRole("Admins"));
});
```

```csharp
app.MapBellhopDashboard("/jobs").RequirePermissionPolicies("JobsViewers", "JobsOperators");
```

Or grant by role directly (`using Bellhop.Dashboard.Security;`). This and `.RequireApiKey()` still
need `builder.Services.AddAuthorization();`, with no policies of your own, or the application
refuses to start:

```csharp
app.MapBellhopDashboard("/jobs")
    .RequireRole(DashboardPermission.View, "Support")
    .RequireRole(DashboardPermission.Operate, "Admins");
```

Other rules: `.RequireAuthorization("Policy")` (one policy for everything), `.RequireClaim(...)`,
`.RequireBasicAuth()` for an app with no authentication of its own (users under
`Bellhop:Dashboard:BasicAuth`, hashes from `DashboardPasswordHash.Create`), `.ReadOnly()`, and
`.RequireApiKey()`, which adds script access through the `Bellhop-Api-Key` header and protects
nothing by itself.

What goes wrong:

- **No rule outside Development:** the application refuses to start. That is deliberate. Add a
  rule; use `.AllowAnonymous()` only when the user asks, and anonymous visitors can then view but
  never operate.
- **A rule but no `AddAuthorization()`:** refuses to start.
- **`RequireAuthorization` but no `AddAuthentication(...)`:** starts, and every dashboard request
  answers 500 ("Unable to find the required 'IAuthenticationService' service").
- **Viewers see payloads.** Mark personal data `[Sensitive]`.

The dashboard is optional: jobs run the same without it.

## Health checks

```csharp
builder.Services.AddHealthChecks().AddBellhopHealthCheck(tags: ["ready"]);
```

```csharp
app.MapHealthChecks("/health/ready", new HealthCheckOptions { Predicate = check => check.Tags.Contains("ready") });
// Liveness runs no check, so a store outage never restarts the pod.
app.MapHealthChecks("/health/live", new HealthCheckOptions { Predicate = _ => false });
```

The check is Unhealthy while the node starts or cannot reach the store, and Healthy again only
after 3 passing runs. Never put it on a liveness probe.

## Metrics, tracing and logs

Bellhop publishes a `Meter` and an `ActivitySource`, both named `"Bellhop"`. With OpenTelemetry:

```csharp
builder.Services.AddOpenTelemetry().WithMetrics(metrics => metrics.AddMeter("Bellhop").AddPrometheusExporter());
```

and, for traces, `.WithTracing(tracing => tracing.AddSource("Bellhop"))`. Enqueue and execution are
linked into one trace across processes; spans never carry payloads.

Metrics: counters `bellhop.jobs.enqueued`, `.started`, `.succeeded`, `.failed`, `.retried`,
`.dead_lettered`; histograms `bellhop.jobs.execution.duration` and `bellhop.jobs.scheduling_lag`
(seconds); gauges `bellhop.queue.depth` and `bellhop.workers.active`. Every node reports the same
queue depth, so aggregate it with `max`, not `sum`. Alert on scheduling lag and on dead letters.

Logs use stable event ids (node 1000s, jobs 2000s, dashboard 3000s, stores 4000s; full list in
`docs/event-ids.md`). Inside a handler, log through `ctx.Logger` or any injected `ILogger`: lines
carry the `JobId`, `JobName`, `Attempt`, `Queue` and `CorrelationId` scope and are captured with the
job for the dashboard. With Serilog, call `UseSerilog(..., writeToProviders: true)`, or nothing is captured.
