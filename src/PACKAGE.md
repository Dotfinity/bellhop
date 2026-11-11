# Bellhop

Background jobs and scheduling for .NET 10 and later: fire-and-forget, delayed and recurring jobs, with retries, dead letters, leases and crash recovery.

> This is a preview of the M1 core. See the [roadmap](https://github.com/Dotfinity/bellhop/blob/main/ROADMAP.md).

```csharp
builder.Services.AddBellhop(bellhop =>
{
    bellhop.UsePostgres(connectionString);
    bellhop.AddJobsFromAssemblyContaining<Program>();
});
```

```csharp
using Bellhop.Attributes;
using Bellhop.Jobs;

[JobName("send-welcome-email")]
public sealed record SendWelcomeEmail(Guid UserId) : IJob;

public sealed class SendWelcomeEmailHandler(IEmailSender email) : IJobHandler<SendWelcomeEmail>
{
    public Task HandleAsync(SendWelcomeEmail job, JobContext ctx, CancellationToken ct)
        => email.SendWelcomeAsync(job.UserId, ct);
}

await jobs.EnqueueAsync(new SendWelcomeEmail(user.Id));
```

- Source, issues and documentation: <https://github.com/Dotfinity/bellhop>
- Licence: [MIT](https://github.com/Dotfinity/bellhop/blob/main/LICENSE), for every package and every future version
- Security reports: <https://github.com/Dotfinity/bellhop/blob/main/SECURITY.md>
