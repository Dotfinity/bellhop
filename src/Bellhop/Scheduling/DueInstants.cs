namespace Bellhop.Scheduling;

/// <summary>
/// The due instants of an active recurring job at a time: every instant of its schedule from its NextRunAt up to that
/// time, which no trigger has run yet, and which of them are late.
/// </summary>
/// <remarks>
/// <para>
/// Only the most recent due instant can be on time: no more than the threshold late. Every older one is late, however
/// recently it fell due, since a later instant fell due before any trigger ran it; with a schedule more frequent than
/// the threshold this keeps a trigger to the one occurrence a policy makes for the newest instant, rather than one per
/// instant of a stalled poll.
/// </para>
/// <para>
/// Every due instant is visited once, so a long outage on a frequent schedule costs one evaluation per instant it
/// passed; only the counts, the ends and the most recent instants are kept.
/// </para>
/// </remarks>
internal sealed class DueInstants
{
    private DueInstants(
        long count,
        DateTimeOffset? first,
        DateTimeOffset? newest,
        long late,
        DateTimeOffset? newestLate,
        IReadOnlyList<DateTimeOffset> onTime,
        IReadOnlyList<DateTimeOffset> mostRecent,
        DateTimeOffset? beforeMostRecent,
        DateTimeOffset? nextAfterNow)
    {
        Count = count;
        First = first;
        Newest = newest;
        Late = late;
        NewestLate = newestLate;
        OnTime = onTime;
        MostRecent = mostRecent;
        BeforeMostRecent = beforeMostRecent;
        NextAfterNow = nextAfterNow;
    }

    /// <summary>How many instants are due.</summary>
    public long Count { get; }

    /// <summary>The first due instant; null when none is.</summary>
    public DateTimeOffset? First { get; }

    /// <summary>The most recent due instant; null when none is.</summary>
    public DateTimeOffset? Newest { get; }

    /// <summary>How many due instants are late: every one but the most recent, and that one too when it is more than the threshold late.</summary>
    public long Late { get; }

    /// <summary>The most recent of the late instants; null when none is late.</summary>
    public DateTimeOffset? NewestLate { get; }

    /// <summary>The most recent due instant when it is no more than the threshold late; otherwise empty.</summary>
    public IReadOnlyList<DateTimeOffset> OnTime { get; }

    /// <summary>The most recent due instants, oldest first, as many as were asked for when that many are due.</summary>
    public IReadOnlyList<DateTimeOffset> MostRecent { get; }

    /// <summary>The due instant just before <see cref="MostRecent"/>; null when every due instant is in it.</summary>
    public DateTimeOffset? BeforeMostRecent { get; }

    /// <summary>The schedule's first instant after the time scanned to; null when it has none.</summary>
    public DateTimeOffset? NextAfterNow { get; }

    /// <summary>
    /// The store time from which a trigger's judgement of these instants no longer holds: when the next instant falls
    /// due, or when the on-time instant becomes late, whichever comes first; null when neither ever happens.
    /// </summary>
    public DateTimeOffset? TriggerLandsBefore(TimeSpan threshold)
    {
        // An instant exactly the threshold late is still on time, so it turns late one tick after.
        DateTimeOffset? turnsLate = OnTime.Count > 0 ? OnTime[0] + threshold + TimeSpan.FromTicks(1) : null;
        return (NextAfterNow, turnsLate) switch
        {
            ({ } next, { } late) => next < late ? next : late,
            ({ } next, null) => next,
            (null, var late) => late,
        };
    }

    /// <summary>
    /// Scans the schedule's instants from <paramref name="nextRunAt"/> up to and including <paramref name="now"/>.
    /// </summary>
    /// <param name="schedule">The job's schedule.</param>
    /// <param name="zone">The zone it is evaluated in.</param>
    /// <param name="nextRunAt">The job's stored NextRunAt, its first instant not yet triggered.</param>
    /// <param name="now">The store's time the instants are judged at.</param>
    /// <param name="threshold">How late an instant may be and still be on time.</param>
    /// <param name="mostRecent">How many of the most recent due instants to keep, at least 1.</param>
    /// <exception cref="InvalidOperationException">The schedule returned an instant that is not later than the one before.</exception>
    public static DueInstants Scan(
        ISchedule schedule, TimeZoneInfo zone, DateTimeOffset nextRunAt, DateTimeOffset now, TimeSpan threshold, int mostRecent)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(mostRecent, 1);
        long count = 0;
        DateTimeOffset? previous = null;
        var recent = new Queue<DateTimeOffset>(mostRecent);
        DateTimeOffset? beforeRecent = null;
        DateTimeOffset? instant = nextRunAt.ToUniversalTime();
        while (instant is { } due && due <= now)
        {
            count++;
            if (recent.Count > 0)
            {
                previous = recent.Last();
            }

            if (recent.Count == mostRecent)
            {
                beforeRecent = recent.Dequeue();
            }

            recent.Enqueue(due);
            instant = Schedule.NextOccurrence(schedule, due, zone);
        }

        DateTimeOffset? newest = count > 0 ? recent.Last() : null;
        var onTime = newest is { } last && now - last <= threshold;
        return new DueInstants(
            count,
            count > 0 ? nextRunAt.ToUniversalTime() : null,
            newest,
            onTime ? count - 1 : count,
            onTime ? previous : newest,
            onTime ? [newest!.Value] : [],
            [.. recent],
            beforeRecent,
            instant);
    }
}
