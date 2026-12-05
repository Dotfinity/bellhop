using System.Collections.Concurrent;
using Microsoft.Extensions.Time.Testing;

namespace Bellhop.Tests.TestSupport;

/// <summary>
/// One node's view of a fake clock that several nodes and a store share: it passes everything to that clock, and records
/// each wait the node's loops start, such as a Task.Delay, once its timer exists, so a test that sees a wait and then moves
/// the clock always fires it. Timeouts, the timers of a CancellationTokenSource, are recorded apart, so a loop's waits
/// are told from the limits it puts on its calls even when the two have the same length.
/// </summary>
internal sealed class LoopWaitClock(FakeTimeProvider inner) : TimeProvider
{
    private readonly ConcurrentQueue<(DateTimeOffset StartedAt, TimeSpan DueTime)> _waits = new();
    private readonly ConcurrentQueue<(DateTimeOffset StartedAt, TimeSpan DueTime)> _timeouts = new();

    public override TimeZoneInfo LocalTimeZone => inner.LocalTimeZone;

    public override long TimestampFrequency => inner.TimestampFrequency;

    public override DateTimeOffset GetUtcNow() => inner.GetUtcNow();

    public override long GetTimestamp() => inner.GetTimestamp();

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = inner.CreateTimer(callback, state, dueTime, period);
        (state is CancellationTokenSource ? _timeouts : _waits).Enqueue((inner.GetUtcNow(), dueTime));
        return timer;
    }

    /// <summary>When the node started its waits of <paramref name="dueTime"/>, oldest first.</summary>
    public IReadOnlyList<DateTimeOffset> WaitsOf(TimeSpan dueTime) => [.. _waits.Where(w => w.DueTime == dueTime).Select(w => w.StartedAt)];

    /// <summary>When the node started its timeouts of <paramref name="dueTime"/>, oldest first.</summary>
    public IReadOnlyList<DateTimeOffset> TimeoutsOf(TimeSpan dueTime) => [.. _timeouts.Where(t => t.DueTime == dueTime).Select(t => t.StartedAt)];

    /// <summary>Whether the node's latest wait of <paramref name="dueTime"/> ends after now: the loop that started it is waiting.</summary>
    public bool IsWaiting(TimeSpan dueTime) => WaitsOf(dueTime) is [.., var last] && last + dueTime > inner.GetUtcNow();
}
