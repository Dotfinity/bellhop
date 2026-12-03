namespace Bellhop.Benchmarks.Tests.Harness;

/// <summary>The options in force on the measured node.</summary>
/// <param name="PollInterval">The node's idle polling interval.</param>
/// <param name="WorkerConcurrency">
/// The most jobs the node runs at once, as the worker options resolved it; null when none was configured and the node
/// uses its default, which Bellhop computes internally, so the record names it rather than restating it.
/// </param>
/// <param name="Store">The store and how it wakes the node.</param>
public sealed record RunOptions(TimeSpan PollInterval, int? WorkerConcurrency, string Store)
{
    public static RunOptions For(BellhopOptions options, BellhopWorkerOptions workerOptions, string store)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(workerOptions);
        return new RunOptions(options.PollInterval, workerOptions.Concurrency, store);
    }
}
