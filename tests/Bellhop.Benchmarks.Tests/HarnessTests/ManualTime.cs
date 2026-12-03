namespace Bellhop.Benchmarks.Tests.HarnessTests;

/// <summary>
/// A clock whose wall time and timestamp move only when a test sets them, so a recorder's readings can be told apart.
/// Timers are the system's: the waits under test use real, short timeouts.
/// </summary>
internal sealed class ManualTime : TimeProvider
{
    private long _utcTicks = new DateTimeOffset(2026, 12, 3, 10, 0, 0, TimeSpan.Zero).UtcTicks;
    private long _timestamp = 1_000;

    public DateTimeOffset UtcNow
    {
        get => new(Interlocked.Read(ref _utcTicks), TimeSpan.Zero);
        set => Interlocked.Exchange(ref _utcTicks, value.UtcTicks);
    }

    public long Timestamp
    {
        get => Interlocked.Read(ref _timestamp);
        set => Interlocked.Exchange(ref _timestamp, value);
    }

    public override DateTimeOffset GetUtcNow() => UtcNow;

    public override long GetTimestamp() => Timestamp;
}
