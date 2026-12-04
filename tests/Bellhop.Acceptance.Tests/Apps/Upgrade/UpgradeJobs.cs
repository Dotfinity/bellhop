using Bellhop;
using Bellhop.Attributes;
using Bellhop.Jobs;
using Microsoft.Extensions.Logging;

namespace AcceptanceUpgrade;

/// <summary>Succeeds at once.</summary>
[JobName("upgrade-step")]
public sealed record PlainStep(string Tag) : IJob;

/// <summary>
/// Holds its first attempt until it is cancelled, or its process is killed, and succeeds any later one: the job left
/// Processing when the node is killed.
/// </summary>
[JobName("upgrade-holds-first-attempt")]
public sealed record HoldsFirstAttempt(string Tag) : IJob;

/// <summary>
/// Fails its first attempt and succeeds its second, which waits 120 seconds, less or more by the retry jitter: the job
/// left Failed. The test's DueAfterSeconds is the same.
/// </summary>
[JobName("upgrade-fails-first-attempt")]
[Retry(2, DelaySeconds = [120])]
public sealed record FailsFirstAttempt(string Tag) : IJob;

/// <summary>Fails for good at once, so it is dead-lettered.</summary>
[JobName("upgrade-gives-up")]
public sealed record GivesUp(string Tag) : IJob;

/// <summary>Succeeds at once; only the nodes configured for it have its handler (see Program.cs).</summary>
[JobName("upgrade-routed-later")]
public sealed record RoutedLater(string Tag) : IJob;

public sealed class PlainStepHandler(ILogger<PlainStepHandler> logger) : IJobHandler<PlainStep>
{
    public Task HandleAsync(PlainStep job, JobContext ctx, CancellationToken ct)
    {
        RunLog.Ran(logger, ctx.JobId.Value, ctx.Attempt, job.Tag);
        return Task.CompletedTask;
    }
}

public sealed class HoldsFirstAttemptHandler(ILogger<HoldsFirstAttemptHandler> logger) : IJobHandler<HoldsFirstAttempt>
{
    public async Task HandleAsync(HoldsFirstAttempt job, JobContext ctx, CancellationToken ct)
    {
        RunLog.Ran(logger, ctx.JobId.Value, ctx.Attempt, job.Tag);
        if (ctx.Attempt == 1)
        {
            await Task.Delay(Timeout.Infinite, ct);
        }
    }
}

public sealed class FailsFirstAttemptHandler(ILogger<FailsFirstAttemptHandler> logger) : IJobHandler<FailsFirstAttempt>
{
    public Task HandleAsync(FailsFirstAttempt job, JobContext ctx, CancellationToken ct)
    {
        RunLog.Ran(logger, ctx.JobId.Value, ctx.Attempt, job.Tag);
        return ctx.Attempt == 1 ? throw new InvalidOperationException($"{job.Tag} fails its first attempt.") : Task.CompletedTask;
    }
}

public sealed class GivesUpHandler(ILogger<GivesUpHandler> logger) : IJobHandler<GivesUp>
{
    public Task HandleAsync(GivesUp job, JobContext ctx, CancellationToken ct)
    {
        RunLog.Ran(logger, ctx.JobId.Value, ctx.Attempt, job.Tag);
        throw new PermanentJobFailureException($"{job.Tag} cannot succeed.");
    }
}

public sealed class RoutedLaterHandler(ILogger<RoutedLaterHandler> logger) : IJobHandler<RoutedLater>
{
    public Task HandleAsync(RoutedLater job, JobContext ctx, CancellationToken ct)
    {
        RunLog.Ran(logger, ctx.JobId.Value, ctx.Attempt, job.Tag);
        return Task.CompletedTask;
    }
}
