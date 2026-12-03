namespace Bellhop.Nodes;

/// <summary>How long a duty waits for the next due instant the store reported, at most its poll interval.</summary>
internal static class DueWait
{
    /// <summary>
    /// The wait for something due <paramref name="untilDue"/> from now: the poll interval when nothing is due, none when
    /// it is due already, which cannot spin, as that pass moves it past its due time.
    /// </summary>
    public static TimeSpan For(TimeSpan? untilDue, TimeSpan interval)
    {
        if (untilDue is not { } due)
        {
            return interval;
        }

        var until = due.Ticks;
        if (until <= 0)
        {
            return TimeSpan.Zero;
        }

        // The rounding below would overflow near TimeSpan.MaxValue; it could only give the interval here anyway.
        if (until >= interval.Ticks)
        {
            return interval;
        }

        // Timers count whole milliseconds, truncated, so one can fire up to a millisecond early: the wait is rounded up
        // and one more added, as a pass that woke before the instant would find nothing due.
        const long Millisecond = TimeSpan.TicksPerMillisecond;
        return TimeSpan.FromTicks(Math.Min((((until + Millisecond - 1) / Millisecond) + 1) * Millisecond, interval.Ticks));
    }
}
