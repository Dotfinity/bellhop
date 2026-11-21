# Getting started

In five minutes you will have a web application that runs background jobs in its own process, keeps them in PostgreSQL and shows them on a dashboard: a fire-and-forget job, a delayed one and a recurring one.

You need the .NET 10 SDK, an ASP.NET Core project (`dotnet new web` makes one) and a PostgreSQL database whose user may create a schema. Bellhop's SQL uses nothing newer than PostgreSQL 12.

## Add the packages and the connection string

```bash
dotnet add package Bellhop.PostgreSql --prerelease
dotnet add package Bellhop.Dashboard --prerelease
dotnet user-secrets init
dotnet user-secrets set "ConnectionStrings:Default" "Host=localhost;Database=app;Username=app;Password=<your password>"
```

The connection string stays out of your source: user secrets while you develop, your host's secret store or environment in production. Bellhop never logs it.

## Program.cs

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

var app = builder.Build();
app.MapBellhopDashboard("/jobs").RequireAuthorization("Admins");
app.Run();
```

That is the whole setup. `UsePostgres` picks the store, `AddJobsFromAssemblyContaining` registers every job handler in your project, and `AddWorker` runs jobs in this process and gives you `IJobClient` to create them.

The dashboard at `/jobs` uses your application's own authorization: `RequireAuthorization("Admins")` lets in the users the `Admins` policy accepts, here users in the Admins role, signed in by your application's authentication (cookies, OpenID Connect, whatever it already uses). Outside Development the application does not start with a dashboard that has no authorization requirement, and it does not start with a requirement but no `AddAuthorization`. The dashboard line is optional; leave it out and jobs run the same. See [the dashboard's access rules](production.md#the-dashboards-access-rules) for view and operate permissions.

The same pieces split across processes when the web tier should never run jobs. Each process registers only what it does, and they meet only in the store:

<!-- snippet: docs/snippets/Bellhop.Docs.GettingStarted/SplitProcesses.cs#split-processes -->
```csharp
// Web API: enqueue jobs and serve the dashboard, never run jobs
builder.Services.AddBellhop(bellhop =>
{
    bellhop.UsePostgres(connectionString);
    bellhop.AddJobsFromAssemblyContaining<Program>();
    bellhop.AddClient();
});
app.MapBellhopDashboard("/jobs").RequireAuthorization("Admins");

// Worker service: run jobs, no dashboard
builder.Services.AddBellhop(bellhop =>
{
    bellhop.UsePostgres(connectionString);
    bellhop.AddJobsFromAssemblyContaining<SendWelcomeEmail>();
    bellhop.AddWorker(worker => worker.Queues = ["default", "reports"]);
});
```

## A job and its handler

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

A job is a record of data with a stable name; the handler is an ordinary class built by dependency injection for each run. `IEmailSender` stands for your own service: register it as usual.

## Enqueue and schedule

<!-- snippet: docs/snippets/Bellhop.Docs.GettingStarted/RegisterUser.cs -->
```csharp
// Anywhere, via DI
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

`EnqueueAsync` stores the job for a worker to run as soon as one is free; `ScheduleAsync` with a delay stores it to run three days from now. Both return once the job is stored.

## A recurring job

<!-- snippet: docs/snippets/Bellhop.Docs.GettingStarted/Jobs/NightlyCleanup.cs -->
```csharp
// A recurring job, declared where it lives
using Bellhop.Attributes;
using Bellhop.Jobs;
using Bellhop.Scheduling;

[JobName("nightly-cleanup")]
[Recurring("nightly-cleanup", "0 3 * * *", TimeMode = TimeMode.Local, TimeZone = "Europe/Sofia", OverlapPolicy = OverlapPolicy.Skip)]
public sealed record NightlyCleanup : IJob;
```

Every night at 03:00 in Sofia, with the clock changes handled, a `NightlyCleanup` job runs; if last night's run is still going, tonight's is skipped. The recurring job needs a handler in your project like any job (`IJobHandler<NightlyCleanup>`), or the application does not start.

## Run it

`dotnet run`. On its first start the node creates the `bellhop` schema in your database and logs a summary of what it runs: the store and schema version, the worker's queues, the jobs and recurring jobs, and the dashboard's access rules. Register a user, and the welcome email goes out within a second; the dashboard at `/jobs` shows the job, the scheduled follow-up and the recurring job.

Things you did not have to do: create a database schema by hand, choose polling intervals, write an authorization filter class, configure a serializer, register a hosted service, or pin package versions.

## Next

- [Concepts](concepts.md): what Bellhop guarantees, and why your handlers should be idempotent
- [Testing your jobs](testing.md)
- [Running in production](production.md)
