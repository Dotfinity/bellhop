namespace Bellhop.Execution;

/// <summary>
/// Where a retry's jitter comes from: a sample from 0 to 1 that moves each retry delay up to
/// <see cref="RetryBackoff.Jitter"/> either way. Random by default, so retries of many jobs spread out; a test harness
/// uses <see cref="None"/>, so the same test retries at the same times on every run.
/// </summary>
internal sealed class RetryJitter(Func<double> sample)
{
    /// <summary>A random sample for each retry.</summary>
    public static readonly RetryJitter Random = new(System.Random.Shared.NextDouble);

    /// <summary>The middle sample, so every retry waits exactly its configured delay.</summary>
    public static readonly RetryJitter None = new(static () => 0.5);

    public double Sample() => sample();
}
