namespace Bellhop;

/// <summary>
/// The options of the worker that <see cref="BellhopBuilder.AddWorker(Action{BellhopWorkerOptions})"/> registers. They
/// are read from the <c>Bellhop:Worker</c> configuration section, and a value set in code wins over configuration.
/// </summary>
public sealed class BellhopWorkerOptions
{
    /// <summary>The configuration section the worker options are read from.</summary>
    public const string SectionName = "Bellhop:Worker";

    /// <summary>The queue a worker drains when no queues are given.</summary>
    public const string DefaultQueue = "default";

    /// <summary>
    /// The queues the worker drains, in order; empty means <see cref="DefaultQueue"/> alone. Assign a new list to
    /// replace the configured one: configuration and code are not merged.
    /// </summary>
    public IReadOnlyList<string> Queues { get; set; } = [];

    /// <summary>The most jobs the node runs at once, at least 1; null for the node default.</summary>
    public int? Concurrency { get; set; }

    /// <summary>
    /// The most LongRunning jobs (<see cref="Attributes.LongRunningAttribute"/>) the node runs at once, at least 1; null
    /// for no separate limit, so only <see cref="Concurrency"/> bounds them.
    /// </summary>
    public int? LongRunningLimit { get; set; }
}
