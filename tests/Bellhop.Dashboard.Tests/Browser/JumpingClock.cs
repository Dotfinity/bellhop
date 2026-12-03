namespace Bellhop.Dashboard.Tests.Browser;

/// <summary>
/// The real clock, which a test can move forward at once: a browser waits in real time, so timers stay real, while the
/// time the store records and the overview judges heartbeats by can jump past NodeLostAfter without waiting for it.
/// </summary>
internal sealed class JumpingClock : TimeProvider
{
    private long _offsetTicks;

    // The real UTC instant the clock is held at, in ticks; zero while it runs.
    private long _heldTicks;

    private TimeSpan Offset => TimeSpan.FromTicks(Interlocked.Read(ref _offsetTicks));

    public void Jump(TimeSpan by)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(by, TimeSpan.Zero);
        Interlocked.Add(ref _offsetTicks, by.Ticks);
    }

    /// <summary>
    /// Stops the time of day where it is, so what the store records until <see cref="Release"/> moves by jumps alone:
    /// an attempt that starts and ends while held runs exactly as long as the jumps between, however slow the machine.
    /// </summary>
    public void Hold() => Interlocked.Exchange(ref _heldTicks, System.GetUtcNow().UtcTicks);

    /// <summary>Lets the time of day run on; it moves forward by the real time spent held.</summary>
    public void Release() => Interlocked.Exchange(ref _heldTicks, 0);

    public override DateTimeOffset GetUtcNow()
    {
        var held = Interlocked.Read(ref _heldTicks);
        return (held == 0 ? System.GetUtcNow() : new DateTimeOffset(held, TimeSpan.Zero)) + Offset;
    }

    // Elapsed times jump too, so a cached overview counts as old once the clock has jumped past PollInterval.
    public override long GetTimestamp() => System.GetTimestamp() + (long)(Offset.TotalSeconds * TimestampFrequency);
}
