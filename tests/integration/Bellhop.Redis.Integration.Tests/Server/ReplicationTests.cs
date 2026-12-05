using Bellhop.Hosting;
using Bellhop.Redis.Reset;
using Bellhop.Redis.Server;
using Bellhop.Redis.Storage;
using Microsoft.Extensions.Logging;
using StackExchange.Redis;

namespace Bellhop.Redis.Tests.Server;

/// <summary>
/// A node on a primary with a replica, two servers in a container of this class's own: the store notes that replication
/// is asynchronous after each connection, not when it leaves Reconciling; and when the replica becomes the primary
/// (REPLICAOF), the store checks the new primary before its next call goes through and reports that server's settings.
/// </summary>
public sealed class ReplicationTests(ReplicatedRedisServer servers) : IClassFixture<ReplicatedRedisServer>, IAsyncLifetime
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _prefix = $"bt-{Guid.NewGuid():N}:";
    private readonly string _name = $"bt-{Guid.NewGuid():N}";

    [Fact]
    [Trait("Req", "REQ-504")]
    [Trait("Req", "REQ-529")]
    public async Task PrimaryWithAReplica_NotesAsynchronousReplicationAfterEachConnection_ButNotOnLeavingReconciling()
    {
        await using var host = RedisHost.Create(b => b.UseRedis(servers.FirstConnectionString + ",name=" + _name, o => o.KeyPrefix = _prefix).AddClient());
        await host.StartAsync();
        var store = (RedisJobStore)host.Store;
        var notice = host.Logged("ReplicationAsynchronous").Should().ContainSingle().Subject;

        await Reconnections.KillAndReconnectAsync(servers.Admin(servers.First), _name, await store.Connection.GetMultiplexerAsync(Ct));
        await Reconnections.UntilAnsweredAsync(store);
        var afterReconnection = host.Logged("ReplicationAsynchronous").Count;
        store.Readiness.EnterReconciling().Should().BeTrue();
        store.Readiness.LeaveReconciling().Should().BeTrue();
        await store.GetSchemaAsync(Ct);

        (notice.EventId.Id, notice.Level, notice.Value("Replicas")).Should().Be((4310, LogLevel.Information, (object)1));
        notice.Message.Should().Contain("asynchronous").And.Contain("failover");
        afterReconnection.Should().Be(2, "the reconnection checked the server again, and it still has its replica");
        host.Logged("ReplicationAsynchronous").Should().HaveCount(2, "leaving Reconciling logs nothing");
    }

    [Fact]
    [Trait("Req", "REQ-529")]
    [Trait("Req", "TECH-69")]
    [Trait("Req", "REQ-500")]
    [Trait("Req", "REQ-503")]
    [Trait("Req", "REQ-531")]
    public async Task RoleChange_TheStoreChecksTheNewPrimaryBeforeItsNextCall_AndReportsThatServersSettings()
    {
        await servers.Admin(servers.Second).ExecuteAsync("CONFIG", "SET", "appendonly", "yes");
        await servers.Admin(servers.Second).ExecuteAsync("CONFIG", "SET", "maxmemory-policy", "allkeys-lru");
        await using var host = RedisHost.Create(b => b.UseRedis(servers.ConnectionString + ",name=" + _name, o => o.KeyPrefix = _prefix).AddClient());
        await host.StartAsync();
        var store = (RedisJobStore)host.Store;
        var multiplexer = await store.Connection.GetMultiplexerAsync(Ct);
        store.Readiness.Server!.Aof.Should().BeFalse("the first primary writes no append-only file");
        await using var recorder = await MonitorRecorder.StartAsync("127.0.0.1", servers.Second, SecretScan.CanaryPassword, Ct);

        await servers.SwapRolesAsync();
        await multiplexer.ConfigureAsync();
        await Reconnections.UntilAnsweredAsync(store);

        var server = store.Readiness.Server!;
        (server.Aof, server.MaxMemoryPolicy, server.Replicas).Should().Be(((bool?)true, "allkeys-lru", (int?)1), "the settings reported are the new primary's");
        host.Logged("ServerMayEvict").Should().ContainSingle("the running node is now on an evicting server")
            .Which.Level.Should().Be(LogLevel.Error);
        host.Logged("PersistenceWithoutAof").Should().ContainSingle("only the first primary writes no append-only file");
        host.Logged("ServerDetected").Should().HaveCount(2);
        host.Host.Node().State.Should().Be(NodeState.Running);

        var lines = await servers.RecordedAsync(recorder, servers.Second);
        var sent = lines.Where(l => l.Name == _name && !l.Line.IsLua).Select(l => l.Line).ToList();
        RecordingChecks.Checks(sent)
            .Should().Equal(["HELLO", "INFO", "EVAL return 1 0"], "the new primary is checked once, on the store's connection to it");
        sent.FindIndex(l => l.Command == "HGET").Should().BeGreaterThan(
            sent.FindIndex(l => l.Command == "EVAL" && l.Arguments[1] == RecordingChecks.ProbeScript), "the call's own read waits for the check");
    }

    [Theory]
    [Trait("Req", "REQ-506")]
    [Trait("Req", "REQ-529")]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task EveryReadingWhileReachable_HasThePersistenceAndMemoryOfTheServerTheStoreIsConnectedTo(int seed)
    {
        const long Tolerance = 128 * 1024;
        var random = new Random(seed);
        var store = new RedisJobStore(
            new RedisConnection(servers.ConnectionString + ",name=" + _name),
            new RedisStoreOptions { KeyPrefix = _prefix },
            new Microsoft.Extensions.Time.Testing.FakeTimeProvider(),
            Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance);
        await using var owned = store;
        var multiplexer = await store.Connection.GetMultiplexerAsync(Ct);
        var actions = Actions(random, 10);
        var readings = 0;
        var failoversChecked = 0;
        var failedOver = false;
        foreach (var action in actions)
        {
            switch (action)
            {
                case "health":
                    var before = await servers.InfoAsync(servers.Primary);
                    var reading = await store.ReadServerAsync(Ct);
                    var after = await servers.InfoAsync(servers.Primary);
                    var where = $"seed {seed}, reading {readings + 1} of {string.Join(", ", actions)}";
                    reading.Data[RedisJobStore.PersistenceKey].Should().Be(after["aof_enabled"] == "1" ? "aof" : "snapshot-or-none", where);
                    reading.Data[RedisJobStore.MaxMemoryKey].Should().Be(long.Parse(after["maxmemory"], System.Globalization.CultureInfo.InvariantCulture), where);
                    var used = (long)reading.Data[RedisJobStore.UsedMemoryKey];
                    var (low, high) = (Bytes(before, "used_memory"), Bytes(after, "used_memory"));
                    used.Should().BeInRange(Math.Min(low, high) - Tolerance, Math.Max(low, high) + Tolerance, where);
                    readings++;
                    failoversChecked += failedOver ? 1 : 0;
                    failedOver = false;
                    break;
                case "persistence":
                    var aof = (await servers.InfoAsync(servers.Primary))["aof_enabled"] == "1";
                    await servers.Admin(servers.Primary).ExecuteAsync("CONFIG", "SET", "appendonly", aof ? "no" : "yes");
                    break;
                case "maxmemory":
                    await servers.Admin(servers.Primary).ExecuteAsync("CONFIG", "SET", "maxmemory", (random.Next(100, 200) * 1024 * 1024).ToString(System.Globalization.CultureInfo.InvariantCulture));
                    break;
                case "growth":
                    await servers.AdminDatabase(servers.Primary).ExecuteAsync("SETRANGE", $"{_name}-growth-{random.Next()}", (512 * 1024) - 1, "x");
                    break;
                case "reconnection":
                    await Reconnections.KillAndReconnectAsync(servers.Admin(servers.Primary), _name, multiplexer);
                    await Reconnections.UntilAnsweredAsync(store);
                    break;
                case "failover":
                    // The replica gets persistence and a maxmemory unlike the primary's, so a reading of the old primary shows.
                    var primary = await servers.InfoAsync(servers.Primary);
                    var replica = servers.Primary == servers.First ? servers.Second : servers.First;
                    await servers.Admin(replica).ExecuteAsync("CONFIG", "SET", "appendonly", primary["aof_enabled"] == "1" ? "no" : "yes");
                    await servers.Admin(replica).ExecuteAsync("CONFIG", "SET", "maxmemory", (Bytes(primary, "maxmemory") + (1024 * 1024)).ToString(System.Globalization.CultureInfo.InvariantCulture));
                    await servers.SwapRolesAsync();
                    await multiplexer.ConfigureAsync();
                    failedOver = true;
                    break;
            }
        }

        readings.Should().BeGreaterThan(2);
        failoversChecked.Should().BePositive("every sequence reads the server right after a failover");
    }

    /// <summary>
    /// A random sequence of <paramref name="count"/> actions with a failover in it, each failover followed by a health-check
    /// run, and one run at the end.
    /// </summary>
    private static List<string> Actions(Random random, int count)
    {
        string[] kinds = ["health", "health", "persistence", "maxmemory", "growth", "reconnection", "failover"];
        var actions = new List<string>();
        for (var i = 0; i < count; i++)
        {
            actions.Add(kinds[random.Next(kinds.Length)]);
        }

        actions.Insert(random.Next(actions.Count + 1), "failover");
        for (var i = actions.Count - 1; i >= 0; i--)
        {
            if (actions[i] == "failover")
            {
                actions.Insert(i + 1, "health");
            }
        }

        actions.Add("health");
        return actions;
    }

    private static long Bytes(IReadOnlyDictionary<string, string> info, string field) =>
        long.Parse(info[field], System.Globalization.CultureInfo.InvariantCulture);

    [Fact]
    [Trait("Req", "REQ-529")]
    public async Task ServerThatAnswersAsAReplicaAfterAReconnection_IsAnOutage_ThatLogsNothing_AndKeepsTheLastCheck()
    {
        await using var host = RedisHost.Create(b => b.UseRedis(servers.FirstConnectionString + ",name=" + _name, o => o.KeyPrefix = _prefix).AddClient());
        await host.StartAsync();
        var store = (RedisJobStore)host.Store;
        var checkedBefore = store.Readiness.Server;
        var logged = ServerLogs(host);

        // The store's connection string names the first server alone, which now answers as the replica.
        await servers.SwapRolesAsync();
        await Reconnections.KillAndReconnectAsync(servers.Admin(servers.First), _name, await store.Connection.GetMultiplexerAsync(Ct));
        await FluentActions.Awaiting(() => store.GetSchemaAsync(Ct)).Should().ThrowAsync<RedisConnectionException>();

        ServerLogs(host).Should().Be(logged, "an outage logs none of the server check's events");
        store.Readiness.Server.Should().BeSameAs(checkedBefore, "the last passing check is kept");
        store.Readiness.State.Should().Be(RedisStoreState.Connecting);
        host.Host.Node().State.Should().Be(NodeState.Running);
    }

    [Fact]
    [Trait("Req", "REQ-529")]
    [Trait("Req", "TECH-69")]
    public async Task ServerDemotedAndPromotedBackOnAConnectionThatStaysOpen_IsCheckedInFullAgain()
    {
        await using var host = RedisHost.Create(b => b.UseRedis(servers.FirstConnectionString + ",name=" + _name, o => o.KeyPrefix = _prefix).AddClient());
        await host.StartAsync();
        var store = (RedisJobStore)host.Store;
        var multiplexer = await store.Connection.GetMultiplexerAsync(Ct);
        var sockets = multiplexer.GetServers().Single().GetCounters().Interactive.SocketCount;
        await using var recorder = await MonitorRecorder.StartAsync("127.0.0.1", servers.First, SecretScan.CanaryPassword, Ct);

        await servers.SwapRolesAsync();
        await multiplexer.ConfigureAsync();
        await FluentActions.Awaiting(() => store.GetSchemaAsync(Ct)).Should().ThrowAsync<RedisConnectionException>("the server answers as a replica");
        await servers.SwapRolesAsync();
        await multiplexer.ConfigureAsync();
        await store.GetSchemaAsync(Ct);

        multiplexer.GetServers().Single().GetCounters().Interactive.SocketCount.Should().Be(sockets, "the connection stayed open");
        var sent = (await servers.RecordedAsync(recorder, servers.First)).Where(l => l.Name == _name && !l.Line.IsLua).Select(l => l.Line).ToList();
        RecordingChecks.Checks(sent).Should().EndWith(["HELLO", "INFO", "EVAL return 1 0"], "the promoted server is checked in full, not recognised by its HELLO");
        host.Logged("ServerDetected").Should().HaveCount(2);
        store.Readiness.State.Should().Be(RedisStoreState.Ready);
    }

    public async ValueTask InitializeAsync()
    {
        if (!servers.IsContainer)
        {
            Assert.Skip($"The suite was given a server ({RedisServer.ConnectionVariable}); it starts no replicated servers then.");
        }

        await servers.ResetAsync();
    }

    public async ValueTask DisposeAsync() => await servers.ResetAsync();

    /// <summary>How many of the server check's events (4306 to 4314) the host has logged.</summary>
    private static int ServerLogs(RedisHost host) => host.Logs.Entries.Count(e => e.EventId.Id is >= 4306 and <= 4314);
}
