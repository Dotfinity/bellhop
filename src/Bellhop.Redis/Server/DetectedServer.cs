namespace Bellhop.Redis.Server;

/// <summary>What the store found when it checked the server on one connection.</summary>
/// <param name="Family">The recognised family, or null when the server names none the store knows.</param>
/// <param name="Name">The name the server gives itself, or the family's when it gives none; "unknown" when neither.</param>
/// <param name="Version">The server's version: its family's own, not the <c>redis_version</c> a compatible server reports.</param>
/// <param name="ScriptingError">The server's error for the trivial script, or null when scripting works.</param>
/// <param name="Aof">Whether the server writes an append-only file; null when it could not be read.</param>
/// <param name="Replicas">How many replicas are connected to the server; null when it could not be read.</param>
/// <param name="MaxMemoryPolicy">The server's maxmemory-policy; null when it could not be read.</param>
/// <param name="Role">The role the server gives itself in HELLO, or in INFO when HELLO gives none; null when neither does.</param>
internal sealed record DetectedServer(
    RedisFamily? Family,
    string Name,
    string Version,
    string? ScriptingError,
    bool? Aof,
    int? Replicas,
    string? MaxMemoryPolicy,
    string? Role = null)
{
    /// <summary>The policy under which the server never evicts a key.</summary>
    public const string NoEviction = "noeviction";

    private const string _unknown = "unknown";

    /// <summary>
    /// Whether <paramref name="role"/> is a primary's: "master", or "primary" as some servers call it. An unknown role
    /// (null) counts as one, as the store then cannot tell.
    /// </summary>
    public static bool IsPrimaryRole(string? role) =>
        role is null
        || string.Equals(role, "master", StringComparison.OrdinalIgnoreCase)
        || string.Equals(role, "primary", StringComparison.OrdinalIgnoreCase);

    /// <summary>Whether the server may evict keys: a policy was read and it is not noeviction.</summary>
    public bool MayEvict => MaxMemoryPolicy is { } policy && !string.Equals(policy, NoEviction, StringComparison.OrdinalIgnoreCase);

    /// <summary>Whether HELLO or INFO gave the server's name, or its family's version field.</summary>
    public bool IsIdentified => Family is not null || !string.Equals(Name, _unknown, StringComparison.Ordinal);

    /// <summary>The server for the startup summary and messages, such as "Valkey 8.1.4"; never a secret.</summary>
    public string Describe() =>
        Family is { } family ? $"{family.Name} {Version}"
        : IsIdentified ? $"{Name} {Version} (not a recognised server family)"
        : "a server that gave neither its name nor its version";

    /// <summary>
    /// Identifies the family and version from the fields of HELLO and INFO: a family's own version field first, then the
    /// server's name, then <c>redis_version</c> with no other name for Redis itself; anything else is not recognised.
    /// </summary>
    public static (RedisFamily? Family, string Name, string Version) Identify(
        IReadOnlyDictionary<string, string> hello, IReadOnlyDictionary<string, string> info)
    {
        var named = RedisServerProbe.Field(info, "server_name") ?? RedisServerProbe.Field(hello, "server");
        foreach (var family in RedisFamily.Compatible)
        {
            if ((RedisServerProbe.Field(info, family.VersionField) ?? RedisServerProbe.Field(hello, family.VersionField)) is { } version)
            {
                return (family, named ?? family.ServerName, version);
            }
        }

        var helloVersion = RedisServerProbe.Field(hello, "version");
        var redisVersion = RedisServerProbe.Field(info, "redis_version");
        foreach (var family in RedisFamily.Compatible)
        {
            if (IsNamed(RedisServerProbe.Field(info, "server_name"), family) || IsNamed(RedisServerProbe.Field(hello, "server"), family))
            {
                return (family, family.ServerName, helloVersion ?? redisVersion ?? _unknown);
            }
        }

        if ((named is null || IsNamed(named, RedisFamily.Redis)) && (helloVersion ?? redisVersion) is { } reported)
        {
            return (RedisFamily.Redis, RedisFamily.Redis.ServerName, reported);
        }

        return (null, named ?? _unknown, helloVersion ?? redisVersion ?? _unknown);
    }

    private static bool IsNamed(string? name, RedisFamily family) =>
        string.Equals(name, family.ServerName, StringComparison.OrdinalIgnoreCase);
}
