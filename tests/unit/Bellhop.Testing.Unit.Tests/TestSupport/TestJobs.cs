using Bellhop.Attributes;
using Bellhop.Jobs;

namespace Bellhop.Testing.Tests.TestSupport;

/// <summary>An application's service that a handler uses.</summary>
public interface IEmailSender
{
    Task SendWelcomeAsync(Guid userId, CancellationToken ct);
}

[JobName("send-welcome-email")]
public sealed record SendWelcomeEmail(Guid UserId) : IJob;

public sealed class SendWelcomeEmailHandler(IEmailSender email) : IJobHandler<SendWelcomeEmail>
{
    public Task HandleAsync(SendWelcomeEmail job, JobContext ctx, CancellationToken ct) => email.SendWelcomeAsync(job.UserId, ct);
}

/// <summary>A job whose handler does what the test's <see cref="Script"/> says for its key.</summary>
[JobName("scripted")]
public sealed record ScriptedJob(int Key) : IJob;

public sealed class ScriptedJobHandler(Script script, IJobClient client, TimeProvider time) : IJobHandler<ScriptedJob>
{
    public Task HandleAsync(ScriptedJob job, JobContext ctx, CancellationToken ct) => script.RunAsync(job, ctx, client, time.GetUtcNow(), ct);
}

/// <summary>A second job type, so a test can tell the types apart.</summary>
[JobName("other")]
public sealed record OtherJob(string Text) : IJob;

public sealed class OtherJobHandler : IJobHandler<OtherJob>
{
    public Task HandleAsync(OtherJob job, JobContext ctx, CancellationToken ct) => Task.CompletedTask;
}

/// <summary>A job whose concurrency key comes from its type, as a recurring job's does, run as its <see cref="Script"/> says.</summary>
[JobName("tenant")]
[Concurrency(TenantJob.Key7)]
public sealed record TenantJob(int Key) : IJob
{
    public const string Key7 = "tenant:7";
}

public sealed class TenantJobHandler(Script script, IJobClient client, TimeProvider time) : IJobHandler<TenantJob>
{
    public Task HandleAsync(TenantJob job, JobContext ctx, CancellationToken ct) =>
        script.RunAsync(new ScriptedJob(job.Key), ctx, client, time.GetUtcNow(), ct);
}

/// <summary>A job whose rate-limit key comes from its type, run as its <see cref="Script"/> says.</summary>
[JobName("rated")]
[RateLimit(RatedJob.RateKey)]
public sealed record RatedJob(int Key) : IJob
{
    public const string RateKey = "rated";
}

public sealed class RatedJobHandler(Script script, IJobClient client, TimeProvider time) : IJobHandler<RatedJob>
{
    public Task HandleAsync(RatedJob job, JobContext ctx, CancellationToken ct) =>
        script.RunAsync(new ScriptedJob(job.Key), ctx, client, time.GetUtcNow(), ct);
}
