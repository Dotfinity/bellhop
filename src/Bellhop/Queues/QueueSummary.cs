using Bellhop.Storage;

namespace Bellhop.Queues;

/// <summary>
/// One queue as <see cref="IJobStore.GetQueuesAsync"/> lists it: how many of the store namespace's jobs wait in it, and
/// the settings operators gave it, which every namespace shares.
/// </summary>
public sealed class QueueSummary
{
    /// <summary>Gets the queue's name.</summary>
    public required string Name { get; init; }

    /// <summary>
    /// Gets how many of the store namespace's jobs are <see cref="Jobs.JobState.Enqueued"/> in the queue, as
    /// <see cref="IJobStore.GetQueueDepthsAsync"/> counts them: those its pause or its limit holds back included; 0 for a
    /// queue listed for its settings alone.
    /// </summary>
    public required long Depth { get; init; }

    /// <summary>Gets whether the queue is paused, in which case no node claims a job from it.</summary>
    public bool IsPaused { get; init; }

    /// <summary>
    /// Gets the most jobs of the queue that may be processing at once across all nodes; null when only each node's own
    /// concurrency limit bounds it.
    /// </summary>
    public int? ConcurrencyLimit { get; init; }
}
