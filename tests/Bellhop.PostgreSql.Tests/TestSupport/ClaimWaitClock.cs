using System.Diagnostics;
using Bellhop.Execution;
using Microsoft.Extensions.Time.Testing;

namespace Bellhop.PostgreSql.Tests.TestSupport;

/// <summary>
/// A node's clock that passes everything to the fake the test moves, and counts the waits the worker's claim loop
/// starts: one after each claim that found no job, until PollInterval passes or the store says work may have arrived.
/// So a test that moves the clock by one PollInterval after each new wait sees the loop poll once per move.
/// </summary>
/// <remarks>
/// The loop is told apart from the duties, which wait PollInterval too, by the stack that starts the timer, and its
/// polls from its lease renewals by their length.
/// </remarks>
internal sealed class ClaimWaitClock(FakeTimeProvider inner, TimeSpan pollInterval) : TimeProvider
{
    private int _waits;

    /// <summary>How many polls the claim loop has started waiting for.</summary>
    public int Waits => Volatile.Read(ref _waits);

    public FakeTimeProvider Fake => inner;

    public override TimeZoneInfo LocalTimeZone => inner.LocalTimeZone;

    public override long TimestampFrequency => inner.TimestampFrequency;

    public override DateTimeOffset GetUtcNow() => inner.GetUtcNow();

    public override long GetTimestamp() => inner.GetTimestamp();

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = inner.CreateTimer(callback, state, dueTime, period);
        if (dueTime == pollInterval && new StackTrace().GetFrames().Any(f => IsClaimLoop(f.GetMethod()?.DeclaringType)))
        {
            Interlocked.Increment(ref _waits);
        }

        return timer;
    }

    private static bool IsClaimLoop(Type? type) =>
        type is not null && (type == typeof(ClaimLoop) || type.DeclaringType == typeof(ClaimLoop));
}
