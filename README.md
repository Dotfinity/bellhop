# Bellhop

Bellhop is a background-job and scheduling library for .NET 10 and later. It is built to be easy to set up, easy to use, and easy to configure when you need to, and to fix the things people complain about in Hangfire and TickerQ.

> **Status:** 1.0.0-rc.2 is the release candidate of 1.0.0. It removes a few APIs that 1.0.0-rc.1 had, listed in the changelog. Unless the candidate turns up a defect, 1.0.0 follows with no code changes, and the compatibility promises start there; see the [changelog](CHANGELOG.md) and the [roadmap](ROADMAP.md).

## What it does

- Fire-and-forget, delayed and recurring jobs; continuations, chains and batches
- Retries with backoff, dead-lettering, cancellation and timeouts
- Multi-node execution with atomic claims and lease-based crash recovery
- Stores: PostgreSQL, SQL Server, SQLite, in-memory, and Redis or Redis-compatible servers (Valkey, Garnet, Dragonfly, Kvrocks)
- A dashboard secured by ASP.NET Core authorization, with live updates, per-job logs, tags, throttling, a launch page, recurring-job management and notifications
- OpenTelemetry traces and metrics, health checks, and a testing package with a fake clock and inline execution
- MIT licensed, with no paid tier and no runtime license checks

## Install

Bellhop runs on .NET 10 and later, with packages built for .NET 10 and .NET 11. Add the core package and the package of the store that keeps your jobs, and the dashboard if you want it:

```bash
dotnet add package Bellhop --prerelease
dotnet add package Bellhop.PostgreSql --prerelease    # or Bellhop.SqlServer, Bellhop.Sqlite, Bellhop.Redis
dotnet add package Bellhop.Dashboard --prerelease     # optional
```

`--prerelease` is needed while the version is a release candidate. The core package also holds the in-memory store. The other packages are `Bellhop.EntityFrameworkCore` (enqueue inside a DbContext's transaction), `Bellhop.Testing` (test jobs with a fake clock and inline execution) and `Bellhop.Storage.Conformance` (the checks for a store written outside this repository).

## Quick start

<!-- snippet: docs/snippets/Bellhop.Docs.GettingStarted/Program.cs -->
```csharp
// Program.cs
using Bellhop;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddBellhop(bellhop =>
{
    bellhop.UsePostgres(builder.Configuration.GetConnectionString("Default")!);
    bellhop.AddJobsFromAssemblyContaining<Program>();
    bellhop.AddWorker();                    // run jobs in this process; also provides IJobClient
});
builder.Services.AddAuthorization(options => options.AddPolicy("Admins", policy => policy.RequireRole("Admins")));
builder.Services.AddApplicationServices();  // your application's own, in Application/ApplicationSetup.cs

var app = builder.Build();
app.MapBellhopDashboard("/jobs").RequireAuthorization("Admins");
app.MapApplicationEndpoints();
app.Run();
```

<!-- snippet: docs/snippets/Bellhop.Docs.GettingStarted/Jobs/SendWelcomeEmail.cs -->
```csharp
// Jobs/SendWelcomeEmail.cs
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

Then `await jobs.EnqueueAsync(new SendWelcomeEmail(user.Id));` from any class that takes `IJobClient`. The [getting-started page](docs/getting-started.md) walks through it. `AddApplicationServices` and `MapApplicationEndpoints` are the sample application's own email service, sign-up and sign-in, which that page shows too.

A job is a plain record with a stable name. The handler is an ordinary class built by dependency injection. No expression trees, no magic strings, and nothing breaks when you rename a class.

## Why it is different

- **Correct under concurrency by construction.** Every claim, recurring trigger and overlap decision is one atomic store operation. No in-process locks pretending to be distributed.
- **Defaults that need no tuning.** Adaptive polling, push notifications where the store supports them, paced cleanup, and a startup summary that tells you what is running.
- **Built in, not bolted on.** The things people install as Hangfire plugins (dashboard auth, per-job logs, tags, concurrency limits, launch forms, recurring-job UI, alerts, HTTP jobs) ship in the box.
- **Nothing is silent and nothing is static.** Every failure is logged with an event id, and everything resolves from DI so tests never fight global state.

## Documents

- [docs/](docs/README.md): the documentation, starting with getting started; published at [bellhop.dotfinity.eu](https://bellhop.dotfinity.eu)
- [.claude/skills/bellhop/](.claude/skills/bellhop/SKILL.md): a skill that teaches an AI coding agent to use Bellhop; copy the folder into your application's `.claude/skills/` or `.agents/skills/` ([AGENTS.md](AGENTS.md) points other agents to it)
- [ROADMAP.md](ROADMAP.md): the public roadmap, milestone by milestone
- [specs/](specs/): the requirements, technical specifications and non-functional requirements, with their formal models
- [stories/](stories/README.md): the implementation plan, in build order, with the decisions made along the way
- [research.md](research.md): the evidence behind them, covering Hangfire and TickerQ, the Redis landscape, the plugin ecosystem and sources

## Support

Issues are triaged on a best-effort basis; there is no guaranteed response time. Report security problems privately as described in [SECURITY.md](SECURITY.md).

## Contributing

Contributions are welcome under MIT; there is no CLA. See [CONTRIBUTING.md](CONTRIBUTING.md) and [GOVERNANCE.md](GOVERNANCE.md).

## License

[MIT](LICENSE), for every package and every future version.
