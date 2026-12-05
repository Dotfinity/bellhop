using Bellhop.Redis.Keys;

namespace Bellhop.Redis;

/// <summary>Configures the Redis store, in <c>UseRedis</c>.</summary>
public sealed class RedisStoreOptions
{
    /// <summary>
    /// The text every key of the store starts with; "bellhop:" by default. Nodes that share a store use the same prefix;
    /// applications with different prefixes on one server do not see each other's jobs.
    /// </summary>
    /// <remarks>
    /// 1 to 64 printable ASCII characters, with no space and no brace: a brace would change the hash tag that keeps the
    /// store's keys in one Cluster slot. Another value fails the host's start with a message that names this option.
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

    /// <summary>
    /// The share of the server's maxmemory above which the health check reports the node Degraded, as a fraction: 0.8,
    /// the default, for 80%. It warns before the server reaches maxmemory, where it refuses writes.
    /// </summary>
    /// <remarks>
    /// The health check compares INFO's used_memory with this share of maxmemory on every run. It has no effect while the
    /// server sets no maxmemory (0, no limit). A value that is not above 0 and at most 1 fails the host's start with a
    /// message that names this option.
    /// </remarks>
    public double MemoryDegradedShare { get; set; } = DefaultMemoryDegradedShare;

    /// <summary>
    /// How long, by the server's clock, the store's generation marker goes unchanged before a worker node advances it to
    /// the server's time; 5 minutes by default. A restore or a failover brings back an older marker, which every worker
    /// that saw a later one reports as a reset; a rollback to data less than this old is not detected.
    /// </summary>
    /// <remarks>
    /// Each advance costs one write. Shorter detects rollbacks to more recent copies, longer writes less. The code-defined
    /// recurring jobs a flush removed come back sooner, with every worker's heartbeat pass, once every LeaseDuration / 3,
    /// so the store adds no timer of its own for them. A value that is not positive fails the host's start with a message
    /// that names this option.
    /// </remarks>
    public TimeSpan RecurringReconcileInterval { get; set; } = DefaultRecurringReconcileInterval;

    internal const double DefaultMemoryDegradedShare = 0.8;

    internal static readonly TimeSpan DefaultRecurringReconcileInterval = TimeSpan.FromMinutes(5);
}
