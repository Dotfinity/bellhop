using System.Diagnostics;
using Bellhop.Nodes;
using Microsoft.Extensions.Time.Testing;

namespace Bellhop.PostgreSql.Tests.TestSupport;

/// <summary>
/// A node's clock that passes everything to the fake the test moves, and counts the waits the recurring trigger duty
/// starts. The duty starts one only once a pass has ended, so a test that moves the clock by one PollInterval after each
/// new wait runs exactly one pass per move, whatever the other duties do.
/// </summary>
/// <remarks>
/// The duty is told apart from the others, which wait PollInterval too, by the stack that starts the timer. A wait of
/// zero starts no timer, so a pass whose job falls due again before the node's clock moves on would go uncounted; the
/// tests that use this keep every job's next run at least a PollInterval away, where the duty waits the full interval.
/// </remarks>
internal sealed class TriggerWaitClock(FakeTimeProvider inner) : TimeProvider
{
    private int _waits;

    /// <summary>How many waits the trigger duty has started: one after each of its passes.</summary>
    public int Waits => Volatile.Read(ref _waits);

    public override TimeZoneInfo LocalTimeZone => inner.LocalTimeZone;

    public override long TimestampFrequency => inner.TimestampFrequency;

    public override DateTimeOffset GetUtcNow() => inner.GetUtcNow();

    public override long GetTimestamp() => inner.GetTimestamp();

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = inner.CreateTimer(callback, state, dueTime, period);
        if (new StackTrace().GetFrames().Any(f => IsTriggerDuty(f.GetMethod()?.DeclaringType)))
        {
            Interlocked.Increment(ref _waits);
        }

        return timer;
    }

    private static bool IsTriggerDuty(Type? type) =>
        type is not null && (type == typeof(RecurringTriggerDuty) || type.DeclaringType == typeof(RecurringTriggerDuty));
}
