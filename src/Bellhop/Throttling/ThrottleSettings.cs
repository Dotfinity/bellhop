namespace Bellhop.Throttling;

/// <summary>The settings an operator gave one throttle key.</summary>
public sealed class ThrottleSettings
{
    /// <summary>Gets the key, compared ordinally.</summary>
    public required string Key { get; init; }

    /// <summary>
    /// Gets the most jobs whose concurrency key this is that may be processing at once across all nodes; null when none
    /// is set, so the key is a mutex, held by one job at a time.
    /// </summary>
    public int? ConcurrencyKeyMax { get; init; }

    /// <summary>Gets the rate limit of the jobs whose rate-limit key this is; null when they are not rate-limited.</summary>
    public RateLimit? RateLimit { get; init; }
}
