namespace Bellhop.Redis.Tests.TestSupport;

/// <summary>How the suite's servers are arranged: <see cref="RedisTarget.TopologyVariable"/> chooses one.</summary>
public enum RedisTopology
{
    /// <summary>One server.</summary>
    Standalone,

    /// <summary>A primary and one replica, which the stores find through a Sentinel.</summary>
    Sentinel,

    /// <summary>A Cluster of three primaries with a replica each.</summary>
    Cluster,
}
