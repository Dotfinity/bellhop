namespace Bellhop.Tests.Scheduling;

/// <summary>A daylight-saving change: the instant it happens, and the offsets before and after it.</summary>
public sealed record ZoneTransition(DateTimeOffset At, TimeSpan Before, TimeSpan After)
{
    public bool IsGap => After > Before;

    /// <summary>The local wall time just before the change, where a gap starts or a repeated range ends.</summary>
    public DateTime LocalBefore => new(At.UtcTicks + Before.Ticks);

    /// <summary>The local wall time just after the change, where a gap ends or a repeated range starts.</summary>
    public DateTime LocalAfter => new(At.UtcTicks + After.Ticks);
}
