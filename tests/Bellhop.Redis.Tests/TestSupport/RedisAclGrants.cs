namespace Bellhop.Redis.Tests.TestSupport;

/// <summary>
/// What an ACL user the store connects as is granted, as docs/redis-key-layout.md documents it under "Commands": the one
/// list the suite's ACL user gets (<see cref="RedisTarget.Acl"/>), so a green run proves the documented list is enough,
/// and a check holds the document to it.
/// </summary>
internal static class RedisAclGrants
{
    /// <summary>The ACL user the stores connect as when <see cref="RedisTarget.Acl"/> is on.</summary>
    public const string User = "bellhop-tests-store";

    /// <summary>The key and channel prefixes of the suite's stores: the tests' own and the default one.</summary>
    public static IReadOnlyList<string> Prefixes { get; } = ["bt-", "bellhop:"];

    /// <summary>The commands every data server grants, as ACL rules.</summary>
    public static IReadOnlyList<string> Server { get; } =
    [
        "+get", "+set", "+del", "+incr", "+decr", "+expire", "+pttl",
        "+hset", "+hget", "+hmget", "+hgetall", "+hincrby", "+hdel",
        "+lpush", "+rpush", "+lrem", "+lrange", "+llen",
        "+zadd", "+zrem", "+zscore", "+zcard", "+zrange", "+zrangebyscore", "+zremrangebyscore", "+zpopmin", "+zrank",
        "+sadd", "+srem", "+smembers", "+sismember",
        "+publish", "+subscribe", "+unsubscribe",
        "+eval", "+evalsha",
        "+time", "+hello", "+info",
        "+echo", "+ping", "+client|setname",
    ];

    /// <summary>
    /// The commands every server of a Cluster grants as well: the slot map, and ASKING, which the client sends before a
    /// command it sends again to the server an ASK redirect names while a slot moves.
    /// </summary>
    public static IReadOnlyList<string> Cluster { get; } = ["+cluster|nodes", "+asking"];

    /// <summary>The commands the primary and replicas of a Sentinel set grant as well.</summary>
    public static IReadOnlyList<string> SentinelSet { get; } = ["+role"];

    /// <summary>The commands the Sentinel grants.</summary>
    public static IReadOnlyList<string> Sentinel { get; } =
        ["+sentinel|get-master-addr-by-name", "+sentinel|masters", "+sentinel|replicas", "+subscribe", "+ping", "+info"];

    /// <summary>The Sentinel's channels the store's client listens to, for a new primary and a new Sentinel.</summary>
    public static IReadOnlyList<string> SentinelChannels { get; } = ["+switch-master", "+sentinel"];

    /// <summary>
    /// The rules of a data server of <paramref name="topology"/>: keys and channels under <paramref name="prefixes"/> (the
    /// suite's when null), and its commands.
    /// </summary>
    public static IReadOnlyList<string> DataServerRules(RedisTopology topology, IReadOnlyList<string>? prefixes = null) =>
    [
        .. (prefixes ?? Prefixes).Select(p => "~" + p + "*"), .. (prefixes ?? Prefixes).Select(p => "&" + p + "*"), .. Server,
        .. topology switch { RedisTopology.Cluster => Cluster, RedisTopology.Sentinel => SentinelSet, _ => [] },
    ];

    /// <summary>The rules of the Sentinel, which keeps no keys.</summary>
    public static IReadOnlyList<string> SentinelRules => [.. SentinelChannels.Select(c => "&" + c), .. Sentinel];
}
