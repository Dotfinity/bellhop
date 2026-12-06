namespace Bellhop.Nodes;

/// <summary>How long a duty waits for its next due instant, at most its poll interval.</summary>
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

        // Rounding up and adding a millisecond covers a timer truncating to whole milliseconds. A timer may still end
        // early, by a tick step of about 15.6 ms on Windows; that wake finds nothing due and waits again, the recurring
        // trigger at once and promotion after its floor.
        const long millisecond = TimeSpan.TicksPerMillisecond;
        return TimeSpan.FromTicks(Math.Min((((until + millisecond - 1) / millisecond) + 1) * millisecond, interval.Ticks));
    }
}
