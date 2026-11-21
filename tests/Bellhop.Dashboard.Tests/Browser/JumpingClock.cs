namespace Bellhop.Dashboard.Tests.Browser;

/// <summary>
/// The real clock, which a test can move forward at once: a browser waits in real time, so timers stay real, while the
/// time the store records and the overview judges heartbeats by can jump past NodeLostAfter without waiting for it.
/// </summary>
internal sealed class JumpingClock : TimeProvider
{
    private long _offsetTicks;

    private TimeSpan Offset => TimeSpan.FromTicks(Interlocked.Read(ref _offsetTicks));

    public void Jump(TimeSpan by)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(by, TimeSpan.Zero);
        Interlocked.Add(ref _offsetTicks, by.Ticks);
    }

    public override DateTimeOffset GetUtcNow() => System.GetUtcNow() + Offset;

    // Elapsed times jump too, so a cached overview counts as old once the clock has jumped past PollInterval.
    public override long GetTimestamp() => System.GetTimestamp() + (long)(Offset.TotalSeconds * TimestampFrequency);
}
