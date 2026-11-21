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

    /// <summary>
    /// The weight of each queue in <see cref="Queues"/> (of <see cref="DefaultQueue"/> when it is empty), at least 1
    /// each; empty for strict order, the default, where a queue is claimed from only while every queue before it has
    /// nothing to claim. Given, the worker claims by smooth weighted round-robin: while every queue has a job it can
    /// claim, each run of claims as long as the weights' sum gives each queue as many claims as its weight, and a queue
    /// with nothing to claim builds no credit while the others share its turns by weight. Every queue needs a weight and
    /// no weight may name another. Read from <c>Bellhop:Worker:QueueWeights:&lt;queue&gt;</c>; assign a new dictionary
    /// to replace the configured one: configuration and code are not merged.
    /// </summary>
    public IReadOnlyDictionary<string, int> QueueWeights { get; set; } = new Dictionary<string, int>(StringComparer.Ordinal);
}
