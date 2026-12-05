using Bellhop.Redis.Keys;
using Bellhop.Redis.Storage;
using StackExchange.Redis;

namespace Bellhop.Redis.Tests.Server;

/// <summary>
/// The run records what it targets, the server, its topology, TLS and the stores' user, and the suite's server is the
/// target the environment chose: a run on a Sentinel set or a Cluster, with TLS or an ACL user, proves the store there
/// only if its stores connected that way. A store on it names the server's family and own version, and checks the
/// primary that holds its keys.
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
    public async Task OnTls_TheStoresConnectToTheTlsPort_AndTheRecorderToAPortOfItsOwn()
    {
        if (!server.IsContainer || !server.Target.Tls || !server.Target.Monitor)
        {
            Assert.Skip("The run's server is not a TLS server the suite started and records.");
        }

        var options = ConfigurationOptions.Parse(server.ConnectionString);
        options.ClientName = $"bellhop-tests-target-{Guid.NewGuid():N}";
        await using var store = await ConnectionMultiplexer.ConnectAsync(options);
        await store.GetDatabase().PingAsync();

        var clients = ((string)(await server.AdminServer.ExecuteAsync("CLIENT", "LIST"))!).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var storePorts = clients.Where(l => l.Contains($" name={options.ClientName} ", StringComparison.Ordinal)).Select(LocalPort).Distinct();
        var recorderPorts = clients.Where(l => Field(l, "flags").Contains('O', StringComparison.Ordinal)).Select(LocalPort).Distinct();

        storePorts.Should().Equal([((System.Net.IPEndPoint)server.AdminServer.EndPoint).Port], "the stores connect over TLS");
        recorderPorts.Should().ContainSingle().Which.Should().NotBe(
            ((System.Net.IPEndPoint)server.AdminServer.EndPoint).Port,
            "Redis 7.2 drops a TLS client that reads slower than it writes, which a run's MONITOR recording is, so it reads a plain port");

        static string Field(string line, string name) =>
            line.Split(' ').Single(f => f.StartsWith(name + "=", StringComparison.Ordinal))[(name.Length + 1)..];

        static int LocalPort(string line)
        {
            var address = Field(line.Trim(), "laddr");
            return int.Parse(address[(address.LastIndexOf(':') + 1)..], System.Globalization.CultureInfo.InvariantCulture);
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

    [Fact]
    [Trait("Req", "TECH-71")]
    [Trait("Req", "REQ-500")]
    [Trait("Req", "TECH-64")]
    public async Task OnValkey_TheStoreNamesValkeyAndItsOwnVersion_NotTheRedisVersionItsInfoReports_FromTheServerThatHoldsItsKeys()
    {
        if (!server.Software.StartsWith("valkey ", StringComparison.Ordinal))
        {
            Assert.Skip($"The run's server is {server.Software}, not Valkey; {RedisServer.ImageVariable}=valkey/valkey:<version> runs the suite on Valkey.");
        }

        var info = (await server.AdminServer.InfoAsync("server")).SelectMany(g => g).ToDictionary(p => p.Key, p => p.Value, StringComparer.OrdinalIgnoreCase);

        var described = await TheStoreDescribesTheRunsServerAsync("Valkey");

        info["redis_version"].Should().Be("7.2.4", "Valkey reports the Redis version it is compatible with in redis_version");
        described.Should().NotContain(info["redis_version"]);
    }

    [Fact]
    [Trait("Req", "TECH-73")]
    [Trait("Req", "REQ-500")]
    [Trait("Req", "TECH-64")]
    public async Task OnRedis_TheStoreNamesRedisAndItsVersion_FromTheServerThatHoldsItsKeys()
    {
        if (!server.Software.StartsWith("redis ", StringComparison.Ordinal))
        {
            Assert.Skip($"The run's server is {server.Software}, not Redis; {RedisServer.ImageVariable}=redis:<version> runs the suite on Redis.");
        }

        await TheStoreDescribesTheRunsServerAsync("Redis");
    }

    /// <summary>
    /// Starts a host on the run's server and checks that its store describes the server as <paramref name="family"/> and
    /// the version INFO gives for it, and that its check ran on the server that holds the store's keys; returns the
    /// startup summary.
    /// </summary>
    private async Task<string> TheStoreDescribesTheRunsServerAsync(string family)
    {
        await using var scope = await RedisTestScope.CreateAsync(server);
        var version = server.Software[(server.Software.IndexOf(' ', StringComparison.Ordinal) + 1)..];
        await using var host = RedisHost.Create(b => b.UseRedis(scope.ConnectionString(), o => o.KeyPrefix = scope.Prefix).AddClient());

        await host.StartAsync();

        var store = (RedisJobStore)host.Store;
        var detected = store.Readiness.Server!;
        (detected.Family?.Name, detected.Version).Should().Be(((string?)family, version));
        host.Logged("ServerDetected").Should().ContainSingle().Which.Value("Server").Should().Be($"{family} {version}");
        var summary = host.Logged("NodeRunning").Should().ContainSingle().Subject.Message;
        summary.Should().Contain($"  Store: RedisJobStore on {family} {version}, namespace default,");
        host.Logged("ServerFamilyNotRecognised").Should().BeEmpty();
        Address((await store.Readiness.GetServerAsync(TestContext.Current.CancellationToken)).EndPoint).Should().Be(
            Address(server.AdminServer.EndPoint),
            "the store checks the primary that holds its keys: on a Cluster the owner of its hash tag's slot, behind a Sentinel the primary it names");
        await host.DisposeAsync();
        (await scope.ViolationsAsync()).Should().BeEmpty();
        return summary;
    }

    // Two multiplexers may give one server's address as different EndPoint types.
    private static string Address(System.Net.EndPoint endPoint) => endPoint switch
    {
        System.Net.IPEndPoint ip => $"{ip.Address}:{ip.Port}",
        System.Net.DnsEndPoint dns => $"{dns.Host}:{dns.Port}",
        var other => other.ToString()!,
    };
}
