namespace Bellhop.Benchmarks.Tests.Harness;

/// <summary>
/// The completion rate over the steady part of a run: the first and last 10% of completions by count are dropped, as
/// they include the node's start and the tail where the queue runs dry.
/// </summary>
/// <param name="JobsPerSecond">Completions between the 10% and 90% marks, divided by the time between them.</param>
/// <param name="Count">The completions after the 10% mark up to and including the 90% mark.</param>
/// <param name="Window">The time between the two marks.</param>
public sealed record SteadyRate(double JobsPerSecond, int Count, TimeSpan Window)
{
    /// <param name="ends">When each job ended, from any common origin, in any order.</param>
    /// <exception cref="ArgumentException">There are fewer than two ends, or the steady part spans no time.</exception>
    public static SteadyRate Of(IEnumerable<TimeSpan> ends) =>
        TryOf(ends, out var whyNone) ?? throw new ArgumentException(whyNone, nameof(ends));

    /// <summary>The rate, or null with the reason when the ends give none, so a run can report it rather than throw.</summary>
    /// <param name="ends">When each job ended, from any common origin, in any order.</param>
    /// <param name="whyNone">Why there is no rate: fewer than two ends, or a steady part that spans no time.</param>
    public static SteadyRate? TryOf(IEnumerable<TimeSpan> ends, out string? whyNone)
    {
        ArgumentNullException.ThrowIfNull(ends);
        var sorted = ends.Order().ToArray();
        var first = sorted.Length / 10;
        var last = sorted.Length - 1 - (sorted.Length / 10);
        if (last <= first)
        {
            whyNone = $"a steady rate needs at least two job ends, and there are {sorted.Length}";
            return null;
        }

        var window = sorted[last] - sorted[first];
        if (window <= TimeSpan.Zero)
        {
            whyNone = "the steady part of the run spans no time, so it has no rate";
            return null;
        }

        var count = last - first;
        whyNone = null;
        return new SteadyRate(count / window.TotalSeconds, count, window);
    }
}
