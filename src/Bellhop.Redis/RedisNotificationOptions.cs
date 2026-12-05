using Bellhop.Redis.Keys;

namespace Bellhop.Redis;

/// <summary>Configures Redis notifications, in <c>UseRedisNotifications</c>.</summary>
public sealed class RedisNotificationOptions
{
    /// <summary>
    /// The text the wake-up channels' names start with; "bellhop:" by default. Nodes that share a store use the same
    /// prefix; nodes with different prefixes on one Redis server do not wake each other.
    /// </summary>
    /// <remarks>
    /// The rules of <see cref="RedisStoreOptions.KeyPrefix"/>: 1 to 64 printable ASCII characters, with no space and no
    /// brace. Another value fails the host's start with a message that names this option. A Bellhop installation that
    /// keeps its jobs in Redis under the same prefix shares the controls channel, and under the same namespace too the
    /// namespace's wake channel, which its nodes leave after their first claim: its signals and these nodes' then wake
    /// the other side for claims that find nothing, which a distinct prefix avoids. docs/redis-key-layout.md names the
    /// channels.
    /// </remarks>
    public string KeyPrefix { get; set; } = RedisKeyPrefix.Default;
}
