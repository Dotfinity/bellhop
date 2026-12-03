namespace Bellhop.Scheduling;

/// <summary>
/// The due instants of an active recurring job at a time: every instant of its schedule from its NextRunAt up to that
/// time, which no trigger has run yet, and which of them are late.
/// </summary>
/// <remarks>
/// <para>
/// Each instant is judged on its own: it is on time when no more than the threshold late, whatever other instants are
/// due with it, and late otherwise. Instants fall due in order, so the late ones come first and the on-time ones after.
/// </para>
/// <para>
/// Every late instant is visited once, so a long outage on a frequent schedule costs one evaluation per instant it
/// passed; only the counts, the ends and the most recent instants are kept. On-time instants are all kept, up to a
/// limit: a scan that reaches it with more due stops there, as <see cref="Partial"/>, so that one trigger write stays
/// within what a store takes in one go, and the next write starts from the first instant it left.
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
        DateTimeOffset? nextAfterNow,
        bool partial)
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
        Partial = partial;
    }

    /// <summary>How many instants the scan covered: every due one, or for a partial scan those up to where it stopped.</summary>
    public long Count { get; }

    /// <summary>The first due instant; null when none is.</summary>
    public DateTimeOffset? First { get; }

    /// <summary>The most recent instant the scan covered; null when none is due.</summary>
    public DateTimeOffset? Newest { get; }

    /// <summary>How many of the instants covered are more than the threshold late.</summary>
    public long Late { get; }

    /// <summary>The most recent of the late instants; null when none is late.</summary>
    public DateTimeOffset? NewestLate { get; }

    /// <summary>Every instant covered that is no more than the threshold late, oldest first; empty when none is.</summary>
    public IReadOnlyList<DateTimeOffset> OnTime { get; }

    /// <summary>The most recent instants covered, oldest first, as many as were asked for when that many are due.</summary>
    public IReadOnlyList<DateTimeOffset> MostRecent { get; }

    /// <summary>The instant covered just before <see cref="MostRecent"/>; null when every instant covered is in it.</summary>
    public DateTimeOffset? BeforeMostRecent { get; }

    /// <summary>
    /// The first instant the scan did not cover, from which the next trigger starts: the schedule's first instant after
    /// the time scanned to, or, for a <see cref="Partial"/> scan, the due instant it stopped at; null when there is none.
    /// </summary>
    public DateTimeOffset? NextAfterNow { get; }

    /// <summary>
    /// Whether the scan stopped at its limit of on-time instants with more due, so <see cref="NextAfterNow"/> is due
    /// already and another trigger is needed at once.
    /// </summary>
    public bool Partial { get; }

    /// <summary>
    /// The store time from which a trigger's judgement of these instants no longer holds: when the next instant falls
    /// due, or when the oldest on-time instant becomes late, whichever comes first; null when neither ever happens. For a
    /// partial scan only the latter counts: the next instant is due already, and the write leaves it to the next trigger.
    /// </summary>
    public DateTimeOffset? TriggerLandsBefore(TimeSpan threshold)
    {
        // An instant exactly the threshold late is still on time, so it turns late one tick after.
        DateTimeOffset? turnsLate = OnTime.Count > 0 ? OnTime[0] + threshold + TimeSpan.FromTicks(1) : null;
        var next = Partial ? null : NextAfterNow;
        return (next, turnsLate) switch
        {
            ({ } n, { } late) => n < late ? n : late,
            ({ } n, null) => n,
            (null, var late) => late,
        };
    }

    /// <summary>
    /// Scans the schedule's instants from <paramref name="nextRunAt"/> up to and including <paramref name="now"/>, or up
    /// to <paramref name="maxOnTime"/> on-time instants.
    /// </summary>
    /// <param name="schedule">The job's schedule.</param>
    /// <param name="zone">The zone it is evaluated in.</param>
    /// <param name="nextRunAt">The job's stored NextRunAt, its first instant not yet triggered.</param>
    /// <param name="now">The store's time the instants are judged at.</param>
    /// <param name="threshold">How late an instant may be and still be on time.</param>
    /// <param name="mostRecent">How many of the most recent instants covered to keep, at least 1.</param>
    /// <param name="maxOnTime">
    /// The most on-time instants to cover, at least 1: the scan stops before the next one beyond it. By default the most
    /// occurrences one trigger write creates.
    /// </param>
    /// <exception cref="InvalidOperationException">The schedule returned an instant that is not later than the one before.</exception>
    public static DueInstants Scan(
        ISchedule schedule,
        TimeZoneInfo zone,
        DateTimeOffset nextRunAt,
        DateTimeOffset now,
        TimeSpan threshold,
        int mostRecent,
        int maxOnTime = RecurringJobRecord.MaxRunAllLimit)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(mostRecent, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxOnTime, 1);
        long count = 0;
        long late = 0;
        DateTimeOffset? newestLate = null;
        var onTime = new List<DateTimeOffset>();
        var recent = new Queue<DateTimeOffset>(mostRecent);
        DateTimeOffset? beforeRecent = null;
        var partial = false;
        DateTimeOffset? instant = nextRunAt.ToUniversalTime();
        while (instant is { } due && due <= now)
        {
            if (now - due > threshold)
            {
                late++;
                newestLate = due;
            }
            else if (onTime.Count == maxOnTime)
            {
                partial = true;
                break;
            }
            else
            {
                onTime.Add(due);
            }

            count++;
            if (recent.Count == mostRecent)
            {
                beforeRecent = recent.Dequeue();
            }

            recent.Enqueue(due);
            instant = Schedule.NextOccurrence(schedule, due, zone);
        }

        return new DueInstants(
            count,
            count > 0 ? nextRunAt.ToUniversalTime() : null,
            count > 0 ? recent.Last() : null,
            late,
            newestLate,
            onTime,
            [.. recent],
            beforeRecent,
            instant,
            partial);
    }
}
