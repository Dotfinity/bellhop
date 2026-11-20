using Bellhop.Attributes;
using Bellhop.Jobs;

namespace Bellhop.Testing.Tests;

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
