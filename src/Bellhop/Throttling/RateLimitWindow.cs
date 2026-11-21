namespace Bellhop.Throttling;

/// <summary>How a <see cref="RateLimit"/> decides which starts lie in its current window.</summary>
public enum RateLimitWindow
{
    /// <summary>
    /// Back-to-back windows of the limit's length, aligned to the Unix epoch on the store's clock: a window starts at
    /// every whole multiple of its length after 1970-01-01T00:00:00Z, so every node sees the same windows.
    /// </summary>
    Fixed = 0,

    /// <summary>The window's length up to the moment of the claim, by the store's clock.</summary>
    Sliding = 1,
}
