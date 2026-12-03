namespace Bellhop.Benchmarks.Tests.Harness;

/// <summary>One reading of the store's clock between two readings of this machine's.</summary>
/// <param name="Before">This machine's clock just before the store was asked.</param>
/// <param name="StoreNow">The store's clock, as it answered.</param>
/// <param name="After">This machine's clock just after the answer came back.</param>
public readonly record struct ClockSample(DateTimeOffset Before, DateTimeOffset StoreNow, DateTimeOffset After)
{
    public TimeSpan RoundTrip => After - Before;

    /// <summary>The store's clock minus this machine's at the round trip's midpoint, when the store most likely read it.</summary>
    public TimeSpan Offset => StoreNow - (Before + (RoundTrip / 2));
}
