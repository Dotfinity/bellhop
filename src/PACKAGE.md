# Bellhop

Background jobs and scheduling for .NET 10 and later: fire-and-forget, delayed and recurring jobs, with retries, dead letters, leases and crash recovery.

> 1.0.0-rc.2 is the release candidate of 1.0.0. It removes a few APIs that 1.0.0-rc.1 had, listed in the changelog. Unless the candidate turns up a defect, 1.0.0 follows with no code changes. See the [changelog](https://github.com/Dotfinity/bellhop/blob/main/CHANGELOG.md).

Bellhop runs on .NET 10 and later, with packages built for .NET 10 and .NET 11. Install the core package and the package of the store that keeps your jobs, and the dashboard if you want it:

```bash
dotnet add package Bellhop --prerelease
dotnet add package Bellhop.PostgreSql --prerelease    # or Bellhop.SqlServer, Bellhop.Sqlite, Bellhop.Redis
dotnet add package Bellhop.Dashboard --prerelease     # optional
```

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

Then `await jobs.EnqueueAsync(new SendWelcomeEmail(user.Id));` from any class that takes `IJobClient`. The [getting-started page](https://bellhop.dotfinity.eu/getting-started/) walks through it. `AddApplicationServices` and `MapApplicationEndpoints` are the sample application's own email service, sign-up and sign-in, which that page shows too.

- Documentation: <https://bellhop.dotfinity.eu>
- Source and issues: <https://github.com/Dotfinity/bellhop>
- Licence: [MIT](https://github.com/Dotfinity/bellhop/blob/main/LICENSE), for every package and every future version
- Security reports: <https://github.com/Dotfinity/bellhop/blob/main/SECURITY.md>
