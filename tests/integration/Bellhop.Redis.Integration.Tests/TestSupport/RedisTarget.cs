namespace Bellhop.Redis.Tests.TestSupport;

/// <summary>
/// What the suite's server is, as the environment chooses it: its topology, whether it listens with TLS only, whether the
/// stores connect as an ACL user other than the default one, and whether MONITOR records the run. With none of the
/// variables set it is one server, without TLS, the stores on the default user, recorded.
/// </summary>
/// <param name="Topology">How the servers are arranged.</param>
/// <param name="Tls">Whether every server the suite starts listens with TLS only.</param>
/// <param name="Acl">Whether the stores connect as <see cref="RedisAclGrants.User"/>, with the documented grants only.</param>
/// <param name="Monitor">Whether a MONITOR recorder records the run, so each test's commands are checked.</param>
public sealed record RedisTarget(RedisTopology Topology, bool Tls, bool Acl, bool Monitor)
{
    public const string TopologyVariable = "BELLHOP_REDIS_TOPOLOGY";
    public const string TlsVariable = "BELLHOP_REDIS_TLS";
    public const string AclVariable = "BELLHOP_REDIS_ACL";
    public const string MonitorVariable = "BELLHOP_REDIS_MONITOR";

    /// <summary>One server, without TLS, the stores on the default user, recorded: a dedicated server's target.</summary>
    public static RedisTarget Plain { get; } = new(RedisTopology.Standalone, Tls: false, Acl: false, Monitor: true);

    /// <summary>The target the environment variables choose.</summary>
    /// <exception cref="InvalidOperationException">A variable holds a value it does not take.</exception>
    public static RedisTarget FromEnvironment() =>
        new(
            Environment.GetEnvironmentVariable(TopologyVariable) is { Length: > 0 } topology
                ? Enum.TryParse<RedisTopology>(topology, ignoreCase: true, out var parsed) && Enum.IsDefined(parsed) && !char.IsDigit(topology[0])
                    ? parsed
                    : throw new InvalidOperationException($"{TopologyVariable} is \"{topology}\"; it takes standalone, sentinel or cluster.")
                : RedisTopology.Standalone,
            Switch(TlsVariable, whenUnset: false),
            Switch(AclVariable, whenUnset: false),
            Switch(MonitorVariable, whenUnset: true));

    private static bool Switch(string variable, bool whenUnset) => Environment.GetEnvironmentVariable(variable) switch
    {
        null or "" => whenUnset,
        "1" => true,
        "0" => false,
        var other => throw new InvalidOperationException($"{variable} is \"{other}\"; it takes 1 or 0."),
    };
}
