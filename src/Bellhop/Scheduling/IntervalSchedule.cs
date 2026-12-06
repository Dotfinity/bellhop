using System.Globalization;

namespace Bellhop.Scheduling;

/// <summary>
/// A schedule that occurs at a fixed interval of elapsed time, created by <see cref="Schedule.Every(TimeSpan)"/>.
/// </summary>
/// <remarks>
/// The occurrences are the instants a whole number of intervals from 1970-01-01T00:00:00Z, so they do not depend on
/// when the schedule is evaluated: <c>Every(TimeSpan.FromHours(1))</c> occurs on every UTC hour, and after a pause
/// the job resumes on the same grid. Time zones and daylight saving never move an occurrence.
/// </remarks>
public sealed class IntervalSchedule : ISchedule
{
    private static readonly long _epochTicks = DateTime.UnixEpoch.Ticks;

    internal IntervalSchedule(TimeSpan interval)
    {
        Interval = interval;
    }

    /// <summary>Gets the interval, a whole number of seconds.</summary>
    public TimeSpan Interval { get; }

    /// <summary>Finds the first occurrence strictly after <paramref name="after"/>.</summary>
    /// <param name="after">The instant to search from.</param>
    /// <param name="timeZone">Not used: an interval occurs at the same instants in every zone.</param>
    /// <returns>The next occurrence in UTC, or null when it would be later than <see cref="DateTimeOffset.MaxValue"/>.</returns>
    public DateTimeOffset? GetNextOccurrence(DateTimeOffset after, TimeZoneInfo timeZone)
    {
        ArgumentNullException.ThrowIfNull(timeZone);

        var interval = Interval.Ticks;
        var intervals = Math.DivRem(after.UtcTicks - _epochTicks, interval, out var remainder);
        if (remainder < 0)
        {
            intervals--;
        }

        var next = intervals + 1;
        if (next > (DateTime.MaxValue.Ticks - _epochTicks) / interval)
        {
            return null;
        }

        return new DateTimeOffset(_epochTicks + (next * interval), TimeSpan.Zero);
    }

    /// <summary>Returns the text <see cref="Schedule.Parse(string)"/> reads back, such as <c>@every 01:30:00</c>.</summary>
    /// <returns>The text.</returns>
    public override string ToString() => $"{ScheduleSyntax.IntervalPrefix} {Interval.ToString("c", CultureInfo.InvariantCulture)}";
}
