using System.Collections.Concurrent;
using Bellhop.Events;
using Bellhop.Jobs;

namespace Bellhop.Tests.TestSupport;

/// <summary>
/// An observer that records the jobs its node raised OnDeadLettered and OnFailed for. A node hands a dead-letter to its
/// alerts before it raises OnDeadLettered, so a job recorded here has reached the node's alerts too.
/// </summary>
public sealed class DeadLetterObserver : IJobEvents
{
    public ConcurrentQueue<JobId> DeadLettered { get; } = new();

    public ConcurrentQueue<JobId> Failed { get; } = new();

    public Task OnDeadLettered(JobEvent jobEvent, CancellationToken ct)
    {
        DeadLettered.Enqueue(jobEvent.JobId);
        return Task.CompletedTask;
    }

    public Task OnFailed(JobEvent jobEvent, CancellationToken ct)
    {
        Failed.Enqueue(jobEvent.JobId);
        return Task.CompletedTask;
    }
}
