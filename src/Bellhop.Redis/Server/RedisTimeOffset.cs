namespace Bellhop.Redis.Server;

/// <summary>
/// What a store adds to every reading of the server's clock before it uses it: zero in production, where nothing changes
/// it, so the store's time is the server's. Tests move it forward to let the store's time pass, since the server's clock
/// cannot be moved; every store a test opens shares one.
/// </summary>
/// <remarks>
/// Only times the store decides with move: what it passes to its scripts and returns. Expiries the server keeps (EXPIRE)
/// run on the server's own clock and do not move, so no decision of the store waits for one to fire.
/// </remarks>
internal sealed class RedisTimeOffset
{
    private long _microseconds;

    /// <summary>The offset in whole microseconds, zero or more.</summary>
    public long Microseconds => Interlocked.Read(ref _microseconds);

    /// <summary>Moves the store's time forward by <paramref name="time"/>, rounded up to whole microseconds.</summary>
    /// <returns>The new offset.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="time"/> is negative.</exception>
    public long Advance(TimeSpan time)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(time, TimeSpan.Zero);
        var microseconds = (time.Ticks + TimeSpan.TicksPerMicrosecond - 1) / TimeSpan.TicksPerMicrosecond;
        return Interlocked.Add(ref _microseconds, microseconds);
    }
}
