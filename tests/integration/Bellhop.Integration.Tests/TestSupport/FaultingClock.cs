using Microsoft.Extensions.Time.Testing;

namespace Bellhop.Tests.TestSupport;

/// <summary>
/// A node's fake clock that the test can make refuse new timers, so a loop that waits on it next faults instead of
/// waiting, as from a bug outside the loop's own failure handling.
/// </summary>
internal sealed class FaultingClock(DateTimeOffset start) : FakeTimeProvider(start)
{
    private Exception? _timerFailure;

    /// <summary>Thrown by every new timer, and so by every Task.Delay on this clock, while set.</summary>
    public Exception? TimerFailure
    {
        get => Volatile.Read(ref _timerFailure);
        set => Volatile.Write(ref _timerFailure, value);
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
        TimerFailure is { } failure ? throw failure : base.CreateTimer(callback, state, dueTime, period);
}
