using System.Collections.Concurrent;
using Microsoft.Extensions.Time.Testing;

namespace Bellhop.Tests.TestSupport;

/// <summary>
/// A node's fake clock that records the length of every one-shot wait started on it, such as a Task.Delay, in the
/// order they start, so a test can see each wait before it moves the clock past it.
/// </summary>
internal sealed class WaitRecordingClock(DateTimeOffset start) : FakeTimeProvider(start)
{
    public ConcurrentQueue<TimeSpan> Waits { get; } = new();

    /// <summary>The same waits with the clock's time when each started, so a test can tell a new wait from an older one.</summary>
    public ConcurrentQueue<(DateTimeOffset StartedAt, TimeSpan DueTime)> Started { get; } = new();

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        // Recorded once the timer exists, so a test that sees the wait and then moves the clock always fires it.
        var timer = base.CreateTimer(callback, state, dueTime, period);
        if (period == Timeout.InfiniteTimeSpan)
        {
            Started.Enqueue((GetUtcNow(), dueTime));
            Waits.Enqueue(dueTime);
        }

        return timer;
    }
}
