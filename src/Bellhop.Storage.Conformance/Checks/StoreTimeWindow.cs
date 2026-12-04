namespace Bellhop.Storage.Conformance.Checks;

/// <summary>
/// When a call took its time from the store's clock, as the suite can bound it: from the store's time read just before the
/// call to the time read just after it, each widened by <see cref="ConformanceStore.ClockStepBack"/>. A clock that cannot
/// be frozen may step back between the first read and the call, which puts the call's time before it, or between the call
/// and the second read, which puts it after that, so both edges move. On a frozen clock both reads give the call's time.
/// </summary>
/// <param name="Earliest">The earliest time the call can have taken.</param>
/// <param name="Latest">The latest time the call can have taken.</param>
internal readonly record struct StoreTimeWindow(DateTimeOffset Earliest, DateTimeOffset Latest)
{
    /// <summary>The window of a call made between the reads <paramref name="before"/> and <paramref name="after"/>.</summary>
    public static StoreTimeWindow Between(DateTimeOffset before, DateTimeOffset after, TimeSpan clockStepBack) =>
        new(before - clockStepBack, after + clockStepBack);
}
