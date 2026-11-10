namespace Bellhop;

/// <summary>
/// What operators have set to hold back claims across every node sharing a store: the maintenance pause, and the
/// queues that are paused or have a concurrency limit.
/// </summary>
public sealed class ProcessingControls
{
    /// <summary>Gets whether the maintenance pause is on, in which case no node claims any job.</summary>
    public required bool MaintenanceOn { get; init; }

    /// <summary>
    /// Gets every queue that is paused or has a concurrency limit, ordered by name (ordinal). A queue not listed is active
    /// and has no limit of its own.
    /// </summary>
    public required IReadOnlyList<QueueSettings> Queues { get; init; }
}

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
