using Bellhop.Attributes;
using Bellhop.Jobs;

namespace Bellhop.Redis.Tests.TestSupport;

/// <summary>A job whose first attempts fail, retried at once, so a run moves it through Failed and back to Enqueued.</summary>
[Retry(3, DelaySeconds = [0])]
public sealed record FlakyJob(int Failures) : IJob;

public sealed class FlakyJobHandler : IJobHandler<FlakyJob>
{
    public Task HandleAsync(FlakyJob job, JobContext ctx, CancellationToken ct) =>
        ctx.Attempt <= job.Failures ? throw new InvalidOperationException("The test's job fails this attempt.") : Task.CompletedTask;
}
