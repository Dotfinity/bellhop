namespace Bellhop.Queues;

/// <summary>The settings an operator gave one queue.</summary>
public sealed class QueueSettings
{
    /// <summary>Gets the queue's name.</summary>
    public required string Name { get; init; }

    /// <summary>Gets whether the queue is paused, in which case no node claims a job from it.</summary>
    public bool IsPaused { get; init; }

    /// <summary>
    /// Gets the most jobs of the queue that may be processing at once across all nodes; null when only each node's own
    /// concurrency limit bounds it.
    /// </summary>
    public int? ConcurrencyLimit { get; init; }
}
