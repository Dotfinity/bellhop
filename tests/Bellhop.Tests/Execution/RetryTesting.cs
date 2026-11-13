using System.Collections.Concurrent;
using Bellhop.Attributes;
using Bellhop.Events;
using Bellhop.Execution;
using Bellhop.Jobs;
using Bellhop.Storage;
using Bellhop.Tests.Events;
using Microsoft.Extensions.DependencyInjection;

namespace Bellhop.Tests.Execution;

/// <summary>What a retry job's handler throws.</summary>
public enum ThrowKind
{
    /// <summary>Returns without an exception.</summary>
    Nothing,

    /// <summary>An InvalidOperationException.</summary>
    Ordinary,

    /// <summary>A PermanentJobFailureException.</summary>
    Permanent,

    /// <summary>An exception derived from PermanentJobFailureException.</summary>
    DerivedPermanent,

    /// <summary>An ordinary exception that holds a PermanentJobFailureException as its inner exception.</summary>
    WrappedPermanent,

    /// <summary>A TaskCanceledException, as from the handler's own HTTP call timing out.</summary>
    Canceled,
}

/// <summary>A job whose handler throws what it says, at every attempt.</summary>
public sealed record RetryJob(int Number, ThrowKind Throw = ThrowKind.Ordinary) : IJob;

/// <summary>A job type whose attribute sets 3 attempts with waits of 7 s and 70 s.</summary>
[Retry(3, DelaySeconds = [7, 70])]
public sealed record AttributedRetryJob(int Number) : IJob;

public sealed class InvalidInputException(string message) : PermanentJobFailureException(message);

public sealed class RetryJobHandler(RetryLog log) : IJobHandler<RetryJob>
{
    public Task HandleAsync(RetryJob job, JobContext ctx, CancellationToken ct)
    {
        log.Attempts.Enqueue((job.Number, ctx.Attempt, ctx.MaxAttempts));
        var message = $"retry job {job.Number} fails at attempt {ctx.Attempt}";
        return job.Throw switch
        {
            ThrowKind.Nothing => Task.CompletedTask,
            ThrowKind.Ordinary => throw new InvalidOperationException(message),
            ThrowKind.Permanent => throw new PermanentJobFailureException(message),
            ThrowKind.DerivedPermanent => throw new InvalidInputException(message),
            ThrowKind.WrappedPermanent => throw new InvalidOperationException(message, new PermanentJobFailureException("inner")),
            ThrowKind.Canceled => throw new TaskCanceledException(message),
            _ => throw new ArgumentOutOfRangeException(nameof(job)),
        };
    }
}

public sealed class AttributedRetryJobHandler(RetryLog log) : IJobHandler<AttributedRetryJob>
{
    public Task HandleAsync(AttributedRetryJob job, JobContext ctx, CancellationToken ct)
    {
        log.Attempts.Enqueue((job.Number, ctx.Attempt, ctx.MaxAttempts));
        throw new InvalidOperationException($"attributed retry job {job.Number} fails at attempt {ctx.Attempt}");
    }
}

/// <summary>What the retry jobs' handlers saw, in order. One per host.</summary>
public sealed class RetryLog
{
    public ConcurrentQueue<(int Number, int Attempt, int MaxAttempts)> Attempts { get; } = new();
}

/// <summary>A retry policy whose answer the test decides, and which remembers what it was asked.</summary>
public sealed class ScriptedRetryPolicy(Func<RetryContext, bool> answer) : IRetryPolicy
{
    public ConcurrentQueue<RetryContext> Asked { get; } = new();

    public bool ShouldRetry(RetryContext context)
    {
        Asked.Enqueue(context);
        return answer(context);
    }
}

/// <summary>Hears successes, failures, dead letters and cancellations, and reads the job through the client when it does.</summary>
public sealed class FailureObserver(EventLog log, IJobClient client) : IJobEvents
{
    public Task OnSucceeded(JobEvent jobEvent, CancellationToken ct) => ReadAsync(nameof(OnSucceeded), jobEvent, ct);

    public Task OnFailed(JobEvent jobEvent, CancellationToken ct) => ReadAsync(nameof(OnFailed), jobEvent, ct);

    public Task OnDeadLettered(JobEvent jobEvent, CancellationToken ct) => ReadAsync(nameof(OnDeadLettered), jobEvent, ct);

    public Task OnCancelled(JobEvent jobEvent, CancellationToken ct) => ReadAsync(nameof(OnCancelled), jobEvent, ct);

    private async Task ReadAsync(string name, JobEvent jobEvent, CancellationToken ct)
    {
        var job = await client.GetAsync(jobEvent.JobId, ct);
        log.States[$"{name} {jobEvent.JobId} {jobEvent.Attempt}"] = (job!.State, job.Attempt);
        await log.Record(name, jobEvent, this);
    }
}

internal static class RetryTesting
{
    /// <summary>Registers the retry jobs on a node, with its own log.</summary>
    public static BellhopBuilder AddRetryJobs(this BellhopBuilder bellhop, RetryLog log)
    {
        bellhop.Services.AddSingleton(log);
        return bellhop.AddJob<RetryJob, RetryJobHandler>().AddJob<AttributedRetryJob, AttributedRetryJobHandler>();
    }

    /// <summary>A store whose clock follows the node's, so a retryAt passes as the test moves the node's clock.</summary>
    public static (ObservedStore Store, FollowingClock Clock) FollowingStore()
    {
        var clock = new FollowingClock();
        return (new ObservedStore(new InMemoryJobStore(clock)), clock);
    }

    /// <summary>The failed attempts the job's history keeps, oldest first.</summary>
    public static IReadOnlyList<JobTransition> Failures(this IJobStore store, JobId id) =>
        [.. store.History(id).Where(t => t.Failure is not null)];
}
