namespace Bellhop.Benchmarks.Tests.Harness;

/// <summary>
/// A summary of measured values: the median (the mean of the two middle values for an even count), p90 and p99 by
/// nearest rank, the largest value and the mean.
/// </summary>
public sealed record Distribution(int Count, double P50, double P90, double P99, double Max, double Mean)
{
    /// <exception cref="ArgumentException"><paramref name="values"/> is empty.</exception>
    public static Distribution Of(IEnumerable<double> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        var sorted = values.Order().ToArray();
        if (sorted.Length == 0)
        {
            throw new ArgumentException("A distribution needs at least one value.", nameof(values));
        }

        return new Distribution(
            sorted.Length,
            Median(sorted),
            NearestRank(sorted, 90),
            NearestRank(sorted, 99),
            sorted[^1],
            sorted.Average());
    }

    /// <summary>The value at rank ⌈percent × n / 100⌉ of the ascending values, in integers so no rounding moves the rank.</summary>
    public static double NearestRank(IReadOnlyList<double> sorted, int percent)
    {
        ArgumentNullException.ThrowIfNull(sorted);
        ArgumentOutOfRangeException.ThrowIfLessThan(percent, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(percent, 100);
        if (sorted.Count == 0)
        {
            throw new ArgumentException("A percentile needs at least one value.", nameof(sorted));
        }

        var rank = (int)((((long)percent * sorted.Count) + 99) / 100);
        return sorted[rank - 1];
    }

    private static double Median(double[] sorted)
    {
        var middle = sorted.Length / 2;
        return sorted.Length % 2 == 1 ? sorted[middle] : (sorted[middle - 1] + sorted[middle]) / 2;
    }
}
