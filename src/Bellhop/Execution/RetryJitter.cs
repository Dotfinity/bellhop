namespace Bellhop.Execution;

/// <summary>
/// Where a retry's jitter comes from: a sample from 0 to 1 that moves each retry delay up to
/// <see cref="RetryBackoff.Jitter"/> either way. Random by default, so retries of many jobs spread out; a test harness
/// uses <see cref="CreateNone"/>, so the same test retries at the same times on every run.
/// </summary>
internal sealed class RetryJitter
{
    private readonly Func<double> _sample;

    private RetryJitter(Func<double> sample) => _sample = sample;

    /// <summary>A random sample for each retry.</summary>
    public static RetryJitter CreateRandom() => new(Random.Shared.NextDouble);

    /// <summary>The middle sample, so every retry waits exactly its configured delay.</summary>
    public static RetryJitter CreateNone() => new(static () => 0.5);

    public double Sample() => _sample();
}
