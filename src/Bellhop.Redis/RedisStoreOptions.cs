namespace Bellhop.Redis;

/// <summary>Configures the Redis store, in <c>UseRedis</c>.</summary>
public sealed class RedisStoreOptions
{
    /// <summary>
    /// The text every key of the store starts with; "bellhop:" by default. Nodes that share a store use the same prefix;
    /// applications with different prefixes on one server do not see each other's jobs.
    /// </summary>
    /// <remarks>
    /// 1 to 64 printable ASCII characters, with no space and no brace: a brace would change the hash tag that keeps a
    /// namespace's keys in one Cluster slot. Another value fails the host's start with a message that names this option.
    /// docs/redis-key-layout.md gives every key the store writes after the prefix.
    /// </remarks>
    public string KeyPrefix { get; set; } = RedisKeyPrefix.Default;

    /// <summary>
    /// How long a worker node may go without a heartbeat, by the server's clock, before its registration is removed; null,
    /// the default, for three heartbeat intervals: <c>Bellhop:LeaseDuration</c>, 60 seconds unless that is configured.
    /// </summary>
    /// <remarks>
    /// Every node's heartbeat removes the registrations older than this, and a removed node registers again with its next
    /// heartbeat. A node without a registration does not count as a running worker: its job names are not routable. A
    /// value that is not positive fails the host's start with a message that names this option.
    /// </remarks>
    public TimeSpan? StaleNodeAge { get; set; }
}
