using System.Diagnostics.CodeAnalysis;

namespace Bellhop.Attributes;

/// <summary>
/// Sets how many attempts a job of this type gets in total, the first one included, and optionally the waits between
/// them.
/// </summary>
/// <param name="maxAttempts">The number of attempts, at least 1.</param>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct, AllowMultiple = false, Inherited = false)]
public sealed class RetryAttribute(int maxAttempts) : Attribute
{
    /// <summary>Gets the number of attempts.</summary>
    public int MaxAttempts { get; } = maxAttempts;

    /// <summary>
    /// Gets or sets the waits after failed attempts, in seconds, as <see cref="BellhopOptions.RetryDelays"/> describes
    /// them; null, the default, for the global delays. From 1 to 100 delays, each from 0 to 30 days.
    /// </summary>
    [SuppressMessage("Performance", "CA1819", Justification = "An attribute argument can only be an array.")]
    public int[]? DelaySeconds { get; set; }
}
