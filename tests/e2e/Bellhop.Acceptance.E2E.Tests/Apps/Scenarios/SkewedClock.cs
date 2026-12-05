namespace AcceptanceScenarios;

/// <summary>
/// The machine's clock read that far off, for a node whose host clock is wrong: only the wall clock moves, while
/// timestamps and timers run as on the machine.
/// </summary>
public sealed class SkewedClock(TimeSpan offset) : TimeProvider
{
    public override DateTimeOffset GetUtcNow() => base.GetUtcNow() + offset;
}
