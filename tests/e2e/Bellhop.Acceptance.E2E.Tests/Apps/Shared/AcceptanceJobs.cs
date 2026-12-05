using Bellhop.Attributes;
using Bellhop.Jobs;
using Microsoft.Extensions.Logging;

namespace AcceptanceApps;

/// <summary>Succeeds at once.</summary>
[JobName("acceptance-ping")]
public sealed record Ping(string Tag) : IJob;

/// <summary>Fails its first attempt and succeeds its second, one second later.</summary>
[JobName("acceptance-fails-once")]
[Retry(3, DelaySeconds = [1])]
public sealed record FailsOnce(string Tag) : IJob;

/// <summary>Fails both of its attempts, so it is dead-lettered.</summary>
[JobName("acceptance-always-fails")]
[Retry(2, DelaySeconds = [1])]
public sealed record AlwaysFails(string Tag) : IJob;

/// <summary>
/// Holds its first attempt until it is cancelled, or its process is killed, and succeeds any later one: the job a test
/// kills a node under.
/// </summary>
[JobName("acceptance-holds-first-attempt")]
public sealed record HoldsFirstAttempt(string Tag) : IJob;

/// <summary>A recurring job declared in code, every two seconds, so several nodes trigger the same instants.</summary>
[JobName("acceptance-tick")]
[Recurring("acceptance-tick", "@every 00:00:02")]
public sealed record Tick : IJob;

public sealed class PingHandler : IJobHandler<Ping>
{
    public Task HandleAsync(Ping job, JobContext ctx, CancellationToken ct) => Task.CompletedTask;
}

public sealed class FailsOnceHandler : IJobHandler<FailsOnce>
{
    public Task HandleAsync(FailsOnce job, JobContext ctx, CancellationToken ct) =>
        ctx.Attempt == 1 ? throw new InvalidOperationException($"{job.Tag} fails its first attempt.") : Task.CompletedTask;
}

public sealed class AlwaysFailsHandler : IJobHandler<AlwaysFails>
{
    public Task HandleAsync(AlwaysFails job, JobContext ctx, CancellationToken ct) =>
        throw new InvalidOperationException($"{job.Tag} fails attempt {ctx.Attempt}.");
}

public sealed partial class HoldsFirstAttemptHandler(ILogger<HoldsFirstAttemptHandler> logger) : IJobHandler<HoldsFirstAttempt>
{
    public async Task HandleAsync(HoldsFirstAttempt job, JobContext ctx, CancellationToken ct)
    {
        if (ctx.Attempt == 1)
        {
            Holding(logger, ctx.JobId.Value);
            await Task.Delay(Timeout.Infinite, ct);
        }
    }

    [LoggerMessage(EventId = 1, Level = LogLevel.Information, Message = "Holding job {JobId} until this process is killed.")]
    private static partial void Holding(ILogger logger, string jobId);
}

public sealed class TickHandler : IJobHandler<Tick>
{
    public Task HandleAsync(Tick job, JobContext ctx, CancellationToken ct) => Task.CompletedTask;
}
