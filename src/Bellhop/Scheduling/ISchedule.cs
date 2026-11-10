namespace Bellhop.Scheduling;

/// <summary>
/// When a recurring job occurs. Bellhop ships cron schedules (<see cref="CronSchedule"/>, <see cref="Cron"/>) and
/// fixed intervals (<see cref="Schedule.Every(TimeSpan)"/>); implement this interface for anything else, such as
/// a calendar of business days.
/// </summary>
/// <remarks>
/// <para>
/// Every node evaluates the schedule independently and must compute the same instants, so an implementation must
/// be deterministic and thread-safe, and must not read the clock or the machine's local time zone.
/// </para>
/// <para>
/// A recurring job's stored definition records its schedule by <see cref="object.ToString"/>. The built-in
/// schedules return a text that <see cref="Schedule.Parse(string)"/> reads back. For an application's own
/// schedule the text is only a label, shown to operators and compared to detect a changed definition, so return
/// one that changes whenever the occurrences do.
/// </para>
/// </remarks>
public interface ISchedule
{
    /// <summary>Finds the first occurrence strictly after <paramref name="after"/>.</summary>
    /// <param name="after">The instant to search from; an occurrence at exactly this instant is not returned.</param>
    /// <param name="timeZone">
    /// The zone the recurring job's time mode gives: <see cref="TimeZoneInfo.Utc"/> unless the job is in
    /// <see cref="TimeMode.Local"/> mode, when it is the job's IANA zone.
    /// </param>
    /// <returns>The next occurrence, or null when the schedule has no further occurrence.</returns>
    DateTimeOffset? GetNextOccurrence(DateTimeOffset after, TimeZoneInfo timeZone);
}
