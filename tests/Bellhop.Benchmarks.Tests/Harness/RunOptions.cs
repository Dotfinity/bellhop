namespace Bellhop.Benchmarks.Tests.Harness;

/// <summary>The options in force on the measured node.</summary>
/// <param name="PollInterval">The node's idle polling interval.</param>
/// <param name="WorkerConcurrency">The most jobs the node runs at once.</param>
/// <param name="DefaultConcurrency">Whether <paramref name="WorkerConcurrency"/> is the default, 2 × the processor count.</param>
/// <param name="Store">The store and how it wakes the node.</param>
public sealed record RunOptions(TimeSpan PollInterval, int WorkerConcurrency, bool DefaultConcurrency, string Store)
{
    /// <summary>The options of a node whose worker concurrency is <paramref name="configuredConcurrency"/>, null for the default.</summary>
    public static RunOptions For(BellhopOptions options, int? configuredConcurrency, int processorCount, string store)
    {
        ArgumentNullException.ThrowIfNull(options);
        return new RunOptions(options.PollInterval, configuredConcurrency ?? (2 * processorCount), configuredConcurrency is null, store);
    }
}
