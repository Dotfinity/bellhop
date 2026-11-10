using System.Globalization;

namespace Bellhop.Scheduling;

/// <summary>Creates schedules: fixed intervals, and schedules read from their text form.</summary>
/// <remarks>For cron schedules see <see cref="Cron"/> and <see cref="CronSchedule.Parse(string)"/>.</remarks>
public static class Schedule
{
    /// <summary>Creates a schedule that occurs every <paramref name="interval"/> of elapsed time.</summary>
    /// <param name="interval">The interval: a whole number of seconds, at least one.</param>
    /// <returns>The schedule.</returns>
    public static IntervalSchedule Every(TimeSpan interval)
    {
        if (IntervalSchedule.Validate(interval) is { } problem)
        {
            throw new ArgumentOutOfRangeException(nameof(interval), interval, $"The interval {interval} is not valid: {problem}.");
        }

        return new IntervalSchedule(interval);
    }

    /// <summary>
    /// Reads a schedule from its text form: a 5- or 6-field cron expression, or an interval written
    /// <c>@every</c> followed by a TimeSpan written in full in its invariant form (hh:mm:ss or d.hh:mm:ss), such as
    /// <c>@every 00:15:00</c> or <c>@every 1.00:00:00</c>.
    /// </summary>
    /// <param name="text">The text.</param>
    /// <returns>The schedule; its <see cref="object.ToString"/> gives the text back.</returns>
    /// <exception cref="FormatException">The text is not a schedule; the message says what is wrong.</exception>
    public static ISchedule Parse(string text)
    {
        ArgumentNullException.ThrowIfNull(text);

        var trimmed = text.Trim();
        if (!trimmed.StartsWith('@'))
        {
            return CronSchedule.Parse(trimmed);
        }

        var parts = trimmed.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 2 || parts[0] != IntervalSchedule.Prefix)
        {
            throw new FormatException(
                $"The schedule \"{text}\" is not valid: a schedule that starts with @ is an interval such as \"{IntervalSchedule.Prefix} 00:15:00\".");
        }

        if (!TimeSpan.TryParseExact(parts[1], "c", CultureInfo.InvariantCulture, out var interval))
        {
            throw new FormatException(
                $"The schedule \"{text}\" is not valid: \"{parts[1]}\" is not a TimeSpan such as 00:15:00 or 1.00:00:00.");
        }

        if (IntervalSchedule.Validate(interval) is { } problem)
        {
            throw new FormatException($"The schedule \"{text}\" is not valid: {problem}.");
        }

        // The "c" parser reads a bare number as days and fills in short forms, so "@every 15" would be 15 days.
        var canonical = interval.ToString("c", CultureInfo.InvariantCulture);
        if (!string.Equals(canonical, parts[1], StringComparison.Ordinal))
        {
            throw new FormatException(
                $"The schedule \"{text}\" is not valid: \"{parts[1]}\" is not written in full as hh:mm:ss or d.hh:mm:ss: it would read as {canonical}.");
        }

        return new IntervalSchedule(interval);
    }

    /// <summary>
    /// The one way the core evaluates a schedule. An application's schedule is outside code, so its answer is
    /// checked: a next occurrence that is not later than <paramref name="after"/> would make a trigger fire forever.
    /// </summary>
    internal static DateTimeOffset? NextOccurrence(ISchedule schedule, DateTimeOffset after, TimeZoneInfo timeZone)
    {
        ArgumentNullException.ThrowIfNull(schedule);

        var next = schedule.GetNextOccurrence(after, timeZone);
        if (next is { } occurrence && occurrence <= after)
        {
            throw new InvalidOperationException(
                $"The schedule {schedule.GetType().FullName} returned {occurrence:O} as its next occurrence after {after:O}; " +
                "an occurrence must be later than the instant it follows.");
        }

        return next?.ToUniversalTime();
    }
}
