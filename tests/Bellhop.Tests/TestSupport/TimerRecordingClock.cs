using System.Collections.Concurrent;
using Microsoft.Extensions.Time.Testing;

namespace Bellhop.Tests.TestSupport;

/// <summary>
/// A node's clock that passes everything to the fake the test moves, and records when each timer was started and for
/// how long, so a test can tell from when a wait the node started counts before it moves the clock on.
/// </summary>
internal sealed class TimerRecordingClock(FakeTimeProvider inner) : TimeProvider
{
    public ConcurrentQueue<(DateTimeOffset StartedAt, TimeSpan DueTime)> Timers { get; } = new();

    public override TimeZoneInfo LocalTimeZone => inner.LocalTimeZone;

    public override long TimestampFrequency => inner.TimestampFrequency;

    public override DateTimeOffset GetUtcNow() => inner.GetUtcNow();

    public override long GetTimestamp() => inner.GetTimestamp();

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        // Recorded once the timer exists, so a test that sees it and then moves the clock always fires it.
        var startedAt = inner.GetUtcNow();
        var timer = inner.CreateTimer(callback, state, dueTime, period);
        Timers.Enqueue((startedAt, dueTime));
        return timer;
    }

    /// <summary>When the node started its timers of <paramref name="dueTime"/>, oldest first.</summary>
    public IReadOnlyList<DateTimeOffset> StartsOf(TimeSpan dueTime) => [.. Timers.Where(t => t.DueTime == dueTime).Select(t => t.StartedAt)];
}
