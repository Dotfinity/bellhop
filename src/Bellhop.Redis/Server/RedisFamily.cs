using System.Collections.Immutable;

namespace Bellhop.Redis.Server;

/// <summary>
/// A family of Redis-compatible servers the store recognises, and the server flags its messages name for it. Recognising a
/// family changes nothing the store sends: the flags are advice in its messages.
/// </summary>
/// <param name="Name">The family's name in messages and the startup summary, such as "Valkey".</param>
/// <param name="ServerName">The name the server gives itself in INFO <c>server_name</c> or HELLO <c>server</c>, such as "valkey".</param>
/// <param name="ScriptingAdvice">How to turn scripting on, when the family has a flag for it.</param>
/// <param name="DurabilityAdvice">How to make the server keep every acknowledged write, when the family has a way.</param>
internal sealed record RedisFamily(string Name, string ServerName, string? ScriptingAdvice, string? DurabilityAdvice)
{
    /// <summary>The field of INFO, and of HELLO on some servers, that holds the family's own version, such as "valkey_version".</summary>
    public string VersionField => ServerName + "_version";

    /// <summary>Redis itself, whose <c>redis_version</c> every compatible server also reports.</summary>
    public static RedisFamily Redis { get; } = new("Redis", "redis", null, _appendOnlyAdvice);

    /// <summary>The families other than Redis, each found by its own version field or its server name.</summary>
    public static ImmutableArray<RedisFamily> Compatible { get; } =
    [
        new("Valkey", "valkey", null, _appendOnlyAdvice),
        new("Garnet", "garnet", "start Garnet with --lua", "start Garnet with --aof and --aof-commit-wait"),
        new("Dragonfly", "dragonfly", null, null),
        new("Kvrocks", "kvrocks", null, null),
        new("KeyDB", "keydb", null, _appendOnlyAdvice),
        new("Redict", "redict", null, _appendOnlyAdvice),
    ];

    private const string _appendOnlyAdvice = "set appendonly yes, with appendfsync always to lose no acknowledged write";
}
