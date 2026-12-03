using StackExchange.Redis;

namespace Bellhop.Redis.Tests;

/// <summary>
/// The run records what it targets, the server, its topology, TLS and the stores' user, and the suite's server is the
/// target the environment chose: a run on a Sentinel set or a Cluster, with TLS or an ACL user, proves the store there
/// only if its stores connected that way.
/// </summary>
public sealed class RedisTargetTests(RedisServer server)
{
    [Fact]
    [Trait("Req", "TECH-64")]
    public async Task TheRun_RecordsItsTarget_AndTheStoresConnectAsItSays()
    {
        TestContext.Current.TestOutputHelper!.WriteLine($"Redis target: {server.Description}");
        TestContext.Current.AddAttachment("redis-target", server.Description);
        var options = ConfigurationOptions.Parse(server.ConnectionString);
        options.ClientName = $"bellhop-tests-target-{Guid.NewGuid():N}";
        await using var store = await ConnectionMultiplexer.ConnectAsync(options);
        await store.GetDatabase().PingAsync();
        var target = server.Target;

        // Valkey names the field server_mode.
        var mode = (await server.AdminServer.InfoAsync("server")).SelectMany(g => g).Single(p => p.Key is "redis_mode" or "server_mode").Value;
        var user = ((string)(await server.AdminServer.ExecuteAsync("CLIENT", "LIST"))!)
            .Split('\n')
            .Where(l => l.Contains($" name={options.ClientName} ", StringComparison.Ordinal))
            .Select(l => l.Split(' ').Single(f => f.StartsWith("user=", StringComparison.Ordinal))["user=".Length..])
            .Distinct()
            .Single();

        server.Description.Should().Contain(target.Topology.ToString().ToLowerInvariant()).And.Contain(server.Software);
        if (server.IsContainer)
        {
            options.Ssl.Should().Be(target.Tls);
            user.Should().Be(target.Acl ? RedisAclGrants.User : "default");
            (options.ServiceName is not null).Should().Be(target.Topology == RedisTopology.Sentinel, "the stores find the primary through the Sentinel");
            mode.Should().Be(target.Topology == RedisTopology.Cluster ? "cluster" : "standalone");
        }
    }

    [Fact]
    [Trait("Req", "TECH-64")]
    [Trait("Req", "TECH-58")]
    public async Task AStoresSubscription_GoesToTheServerThatHoldsItsKeys()
    {
        var options = ConfigurationOptions.Parse(server.ConnectionString);
        options.ClientName = $"bellhop-tests-target-{Guid.NewGuid():N}";
        await using var store = await ConnectionMultiplexer.ConnectAsync(options);
        var channel = new RedisKeys($"bt-{Guid.NewGuid():N}:", "default").NamespaceChannel;

        await store.GetSubscriber().SubscribeAsync(channel, (_, _) => { });

        // A Cluster server counts only its own subscribers.
        var subscribers = new Dictionary<string, long>();
        foreach (var each in server.Admin.GetServers())
        {
            subscribers[$"{each.EndPoint}{(each.EndPoint.Equals(server.AdminServer.EndPoint) ? " (holds the keys)" : "")}"] =
                (long)((RedisResult[])(await each.ExecuteAsync("PUBSUB", "NUMSUB", channel.ToString()))!)[1];
        }

        subscribers.Where(s => s.Value > 0).Select(s => s.Key).Should().Equal(
            [$"{server.AdminServer.EndPoint} (holds the keys)"],
            "the client routes a channel by the slot of its hash tag, so the store's wake channels are on the server of its keys, where MONITOR records them");
    }
}
