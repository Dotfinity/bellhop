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
    public static SteadyRate Of(IEnumerable<TimeSpan> ends)
    {
        ArgumentNullException.ThrowIfNull(ends);
        var sorted = ends.Order().ToArray();
        var first = sorted.Length / 10;
        var last = sorted.Length - 1 - (sorted.Length / 10);
        if (last <= first)
        {
            throw new ArgumentException($"A steady rate needs at least two job ends; there are {sorted.Length}.", nameof(ends));
        }

        var window = sorted[last] - sorted[first];
        if (window <= TimeSpan.Zero)
        {
            throw new ArgumentException("The steady part of the run spans no time, so it has no rate.", nameof(ends));
        }

        var count = last - first;
        return new SteadyRate(count / window.TotalSeconds, count, window);
    }
}
