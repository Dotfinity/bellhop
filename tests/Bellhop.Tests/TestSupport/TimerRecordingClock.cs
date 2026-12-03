using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.Time.Testing;

namespace Bellhop.Tests.TestSupport;

/// <summary>
/// A node's clock that passes everything to the fake the test moves, and records when each timer was started and for
/// how long, so a test can tell from when a wait the node started counts before it moves the clock on.
/// </summary>
/// <remarks>
/// A timer that limits a call, the one a CancellationTokenSource made with a delay starts, is marked, so it is never
/// taken for a wait of the same length. Each timer also names the Bellhop type that started it, read from the stack, so
/// one duty's waits are told apart from the others' of the same length.
/// </remarks>
internal sealed class TimerRecordingClock(FakeTimeProvider inner) : TimeProvider
{
    // The mark rests on how the runtime starts such a source's timer: a change there fails every test that records
    // timers, instead of letting a limit pass for a wait again.
    static TimerRecordingClock()
    {
        var probe = new TimerRecordingClock(new FakeTimeProvider());
        using (new CancellationTokenSource(TimeSpan.FromSeconds(1), probe))
        {
            if (!probe.Timers.Single().LimitsACall)
            {
                throw new InvalidOperationException("A CancellationTokenSource made with a delay no longer starts its timer with itself as the state.");
            }
        }
    }

    private static readonly Assembly BellhopAssembly = typeof(BellhopOptions).Assembly;

    private readonly ConcurrentQueue<(DateTimeOffset StartedAt, TimeSpan DueTime, Type? StartedBy)> _starters = new();

    public ConcurrentQueue<(DateTimeOffset StartedAt, TimeSpan DueTime, bool LimitsACall)> Timers { get; } = new();

    public override TimeZoneInfo LocalTimeZone => inner.LocalTimeZone;

    public override long TimestampFrequency => inner.TimestampFrequency;

    public override DateTimeOffset GetUtcNow() => inner.GetUtcNow();

    public override long GetTimestamp() => inner.GetTimestamp();

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        // Recorded once the timer exists, so a test that sees it and then moves the clock always fires it.
        var startedAt = inner.GetUtcNow();
        var timer = inner.CreateTimer(callback, state, dueTime, period);
        // A CancellationTokenSource made with a delay starts its timer with itself as the state.
        Timers.Enqueue((startedAt, dueTime, state is CancellationTokenSource));
        _starters.Enqueue((startedAt, dueTime, StarterOnTheStack()));
        return timer;
    }

    /// <summary>When <paramref name="starter"/> started its timers, oldest first, and for how long.</summary>
    public IReadOnlyList<(DateTimeOffset StartedAt, TimeSpan DueTime)> StartedBy(Type starter) =>
        [.. _starters.Where(t => t.StartedBy == starter).Select(t => (t.StartedAt, t.DueTime))];

    /// <summary>When the node started its timers of <paramref name="dueTime"/>, oldest first.</summary>
    public IReadOnlyList<DateTimeOffset> StartsOf(TimeSpan dueTime) => [.. Timers.Where(t => t.DueTime == dueTime).Select(t => t.StartedAt)];

    // The innermost Bellhop frame, its async state machine or lambda class taken as the type that declares it.
    private static Type? StarterOnTheStack()
    {
        foreach (var frame in new StackTrace(1, fNeedFileInfo: false).GetFrames())
        {
            var type = frame.GetMethod()?.DeclaringType;
            if (type is null || type.Assembly != BellhopAssembly)
            {
                continue;
            }

            while (type.DeclaringType is { } outer && type.IsDefined(typeof(CompilerGeneratedAttribute), inherit: false))
            {
                type = outer;
            }

            return type;
        }

        return null;
    }
}
