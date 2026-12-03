namespace Bellhop.Scheduling;

/// <summary>
/// The next occurrences of a schedule that is not stored yet, such as one being typed into the dashboard. It is the
/// evaluation adding or editing a recurring job stores as its next run, followed by the one
/// <see cref="IRecurringJobManager.GetNextOccurrencesAsync"/> continues with, so a preview equals what saving the
/// schedule would give.
/// </summary>
internal static class SchedulePreview
{
    /// <summary>
    /// The schedule's next occurrences after <paramref name="now"/>, within the validity window, as UTC instants: at
    /// most <paramref name="count"/>, fewer when the schedule or the window has no more.
    /// </summary>
    /// <param name="schedule">The parsed schedule, without its validity window.</param>
    /// <param name="timeZone">The zone the schedule is evaluated in, as <see cref="ScheduleTimeZone.Resolve"/> gives it.</param>
    /// <param name="activeFrom">The window's first instant, or null when it has none.</param>
    /// <param name="activeUntil">The window's last instant, or null when it has none.</param>
    /// <param name="now">The store's time, as adding or editing the job would read it.</param>
    /// <param name="count">The most occurrences to give, at least 1.</param>
    /// <exception cref="ArgumentNullException"><paramref name="schedule"/> or <paramref name="timeZone"/> is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="count"/> is less than 1.</exception>
    /// <exception cref="InvalidOperationException">The schedule returned an occurrence that does not move on.</exception>
    public static IReadOnlyList<DateTimeOffset> NextOccurrences(
        ISchedule schedule, TimeZoneInfo timeZone, DateTimeOffset? activeFrom, DateTimeOffset? activeUntil, DateTimeOffset now, int count)
    {
        ArgumentNullException.ThrowIfNull(schedule);
        ArgumentNullException.ThrowIfNull(timeZone);
        ArgumentOutOfRangeException.ThrowIfLessThan(count, 1);

        var windowed = ValidityWindow.Apply(schedule, activeFrom, activeUntil);
        return Schedule.NextOccurrences(windowed, Schedule.NextOccurrence(windowed, now, timeZone), timeZone, count);
    }
}
