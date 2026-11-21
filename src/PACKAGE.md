# Bellhop

Background jobs and scheduling for .NET 10 and later: fire-and-forget, delayed and recurring jobs, with retries, dead letters, leases and crash recovery.

> This is a preview of the M1 core. See the [roadmap](https://github.com/Dotfinity/bellhop/blob/main/ROADMAP.md).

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

Then `await jobs.EnqueueAsync(new SendWelcomeEmail(user.Id));` from any class that takes `IJobClient`. The [getting-started page](https://github.com/Dotfinity/bellhop/blob/main/docs/getting-started.md) walks through it. `AddApplicationServices` and `MapApplicationEndpoints` are the sample application's own email service, sign-up and sign-in, which that page shows too.

- Source, issues and documentation: <https://github.com/Dotfinity/bellhop>
- Licence: [MIT](https://github.com/Dotfinity/bellhop/blob/main/LICENSE), for every package and every future version
- Security reports: <https://github.com/Dotfinity/bellhop/blob/main/SECURITY.md>
