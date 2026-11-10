using System.Collections.ObjectModel;
using System.Globalization;

namespace Bellhop.Execution;

/// <summary>
/// The retry delays of a job: the wait after its first, second, third... failed attempt, the last one repeating for
/// any later attempt, each spread by a jitter of up to a fifth either way.
/// </summary>
internal static class RetryBackoff
{
    /// <summary>The attempts a job gets in all when nothing sets them.</summary>
    public const int DefaultMaxAttempts = 5;

    /// <summary>The most delays a list may hold; the last one repeats, so more would never be reached by most jobs.</summary>
    public const int MaxDelayCount = 100;

    /// <summary>How far a wait may stray from its delay, as a fraction of it, either way.</summary>
    public const double Jitter = 0.2;

    /// <summary>The longest delay; a job waiting longer than its dead letters are kept for is a mistake.</summary>
    public static readonly TimeSpan MaxDelay = TimeSpan.FromDays(30);

    /// <summary>10 s, 1 min, 5 min and 30 min.</summary>
    public static readonly IReadOnlyList<TimeSpan> DefaultDelays = new ReadOnlyCollection<TimeSpan>(
    [
        TimeSpan.FromSeconds(10), TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(30),
    ]);

    /// <summary>
    /// The wait before the attempt after <paramref name="failedAttempt"/>: its delay, stretched or shrunk by up to
    /// <see cref="Jitter"/> as <paramref name="sample"/> (from 0 up to 1) says, so jobs that fail together do not all
    /// come back together.
    /// </summary>
    public static TimeSpan Delay(IReadOnlyList<TimeSpan> delays, int failedAttempt, double sample)
    {
        var delay = delays[Math.Clamp(failedAttempt - 1, 0, delays.Count - 1)];
        var factor = 1 - Jitter + (2 * Jitter * Math.Clamp(sample, 0, 1));
        return TimeSpan.FromTicks((long)(delay.Ticks * factor));
    }

    /// <summary>Why the delays cannot be used, or null when they can.</summary>
    public static string? FindProblem(IReadOnlyList<TimeSpan> delays)
    {
        if (delays.Count == 0)
        {
            return "The list is empty; give at least one delay.";
        }

        if (delays.Count > MaxDelayCount)
        {
            return $"The list has {delays.Count} delays; at most {MaxDelayCount} are allowed, and the last one repeats.";
        }

        for (var i = 0; i < delays.Count; i++)
        {
            if (delays[i] < TimeSpan.Zero || delays[i] > MaxDelay)
            {
                return $"Delay {i} is {Format(delays[i])}; each delay must be from zero to {MaxDelay.TotalDays.ToString(CultureInfo.InvariantCulture)} days.";
            }
        }

        return null;
    }

    /// <summary>A copy the caller cannot change afterwards.</summary>
    public static IReadOnlyList<TimeSpan> Copy(IEnumerable<TimeSpan> delays) => new ReadOnlyCollection<TimeSpan>([.. delays]);

    public static string Format(TimeSpan delay) => delay.ToString("c", CultureInfo.InvariantCulture);
}
