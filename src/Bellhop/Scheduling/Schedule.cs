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
        if (ScheduleSyntax.FindIntervalProblem(interval) is { } problem)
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

        var cron = ScheduleSyntax.Read(text, out var interval);
        return cron is null ? new IntervalSchedule(interval) : new CronSchedule(cron);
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

    /// <summary>
    /// A schedule's occurrences from <paramref name="first"/> on: <paramref name="first"/>, then each UTC
    /// <see cref="NextOccurrence"/> after the one before, at most <paramref name="count"/>, fewer when the schedule has
    /// no more. Every list of next occurrences the core gives is built here, so a preview and a stored job's next runs
    /// agree.
    /// </summary>
    /// <param name="schedule">The schedule, already limited to any validity window.</param>
    /// <param name="first">The first occurrence, or null when the schedule has none.</param>
    /// <param name="timeZone">The zone the schedule is evaluated in.</param>
    /// <param name="count">The most occurrences to give, at least 1.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="count"/> is less than 1.</exception>
    /// <exception cref="InvalidOperationException">The schedule returned an occurrence that does not move on.</exception>
    internal static IReadOnlyList<DateTimeOffset> NextOccurrences(ISchedule schedule, DateTimeOffset? first, TimeZoneInfo timeZone, int count)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(count, 1);

        var occurrences = new List<DateTimeOffset>(count);
        var next = first;
        while (next is { } occurrence)
        {
            occurrences.Add(occurrence);
            if (occurrences.Count == count)
            {
                break;
            }

            next = NextOccurrence(schedule, occurrence, timeZone);
        }

        return occurrences;
    }
}
