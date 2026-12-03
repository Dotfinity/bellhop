using System.Globalization;

namespace Bellhop.Benchmarks.Tests.Harness;

/// <summary>
/// How far the store's clock, which decides when a job is due, is ahead of this machine's, which times the handlers'
/// starts. A lag measured as a handler's start minus a due instant is off by exactly this much, so lags are trusted
/// only while it stays within <see cref="Tolerance"/>.
/// </summary>
/// <param name="Offset">The store's clock minus this machine's; negative when the store is behind.</param>
/// <param name="RoundTrip">The round trip of the reading the offset came from; the offset is uncertain by half of it.</param>
public sealed record ClockOffset(TimeSpan Offset, TimeSpan RoundTrip)
{
    /// <summary>
    /// The largest offset at which lags still stand: 5% of the tightest lag bound, 100 ms, and far above what two
    /// clocks on one host show. A server in a VM or on another host can be further off, and its lags would then
    /// measure the clocks rather than Bellhop.
    /// </summary>
    public static readonly TimeSpan Tolerance = TimeSpan.FromMilliseconds(5);

    /// <summary>Why the lags cannot be trusted, or null when the clocks agree within <see cref="Tolerance"/>.</summary>
    public string? Disagreement =>
        Offset.Duration() > Tolerance
            ? string.Create(
                CultureInfo.InvariantCulture,
                $"the store's clock is {Offset.Duration().TotalMilliseconds:0.###} ms {(Offset > TimeSpan.Zero ? "ahead of" : "behind")} this machine's, more than the {Tolerance.TotalMilliseconds:0} ms tolerated, so lags measured against its due instants cannot be trusted")
            : null;

    /// <summary>The offset of the sample with the shortest round trip, whose reading is the least uncertain.</summary>
    /// <exception cref="ArgumentException">There are no samples.</exception>
    public static ClockOffset FromSamples(IEnumerable<ClockSample> samples)
    {
        ArgumentNullException.ThrowIfNull(samples);
        var all = samples.ToList();
        if (all.Count == 0)
        {
            throw new ArgumentException("A clock offset needs at least one sample.", nameof(samples));
        }

        var best = all.MinBy(s => s.RoundTrip);
        return new ClockOffset(best.Offset, best.RoundTrip);
    }
}
