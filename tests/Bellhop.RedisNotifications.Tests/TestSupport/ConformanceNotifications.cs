namespace Bellhop.RedisNotifications.Tests.TestSupport;

/// <summary>Puts Redis notifications on every store a conformance adapter creates.</summary>
internal static class ConformanceNotifications
{
    /// <summary>
    /// The configuration of one conformance store's stores: notifications on <paramref name="redis"/>, under a prefix of
    /// their own, so no other test's wake-ups end their waits and a wait the suite checks ends only by their own writes.
    /// </summary>
    public static Action<BellhopBuilder> On(RedisServer redis)
    {
        var prefix = $"bt-{Guid.NewGuid():N}:";
        return bellhop => bellhop.UseRedisNotifications(redis.ConnectionString, o => o.KeyPrefix = prefix);
    }
}
