namespace Bellhop.Attributes;

/// <summary>
/// Sets the rate-limit key of jobs of this type: when a rate limit is set for the key through
/// <see cref="Throttling.IThrottleManager"/>, it bounds how many of the key's jobs start in each window across all nodes.
/// </summary>
/// <param name="key">The rate-limit key, taken literally: it holds no placeholder.</param>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct, AllowMultiple = false, Inherited = false)]
public sealed class RateLimitAttribute(string key) : Attribute
{
    /// <summary>Gets the rate-limit key.</summary>
    public string Key { get; } = key;
}
