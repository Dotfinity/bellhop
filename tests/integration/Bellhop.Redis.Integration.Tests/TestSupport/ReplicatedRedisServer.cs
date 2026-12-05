using System.Globalization;
using StackExchange.Redis;

namespace Bellhop.Redis.Tests.TestSupport;

/// <summary>
/// Two servers in one container of the suite's image, of one test class's own: <see cref="First"/> starts as the primary
/// and <see cref="Second"/> as its replica. Each listens on a port the host publishes under the same number, so the
/// addresses the servers announce to each other also reach them from the tests. <see cref="SwapRolesAsync"/> makes the
/// replica the primary, as a failover does, and <see cref="ResetAsync"/> puts the first server back.
/// <see cref="StartSentinelAsync"/> adds a Sentinel that watches them, on a third published port, for a class that
/// fails over through it; such a class swaps no roles by hand.
/// </summary>
/// <remarks>When the suite was given a server, there is none, and the tests that need it skip.</remarks>
public sealed class ReplicatedRedisServer : IAsyncLifetime
{
    private string? _container;
    private ConnectionMultiplexer? _firstAdmin;
    private ConnectionMultiplexer? _secondAdmin;

    /// <summary>Whether the container runs; false when the suite was given a server.</summary>
    public bool IsContainer => _container is not null;

    /// <summary>The port of the server that starts as the primary.</summary>
    public int First { get; private set; }

    /// <summary>The port of the server that starts as the replica.</summary>
    public int Second { get; private set; }

    /// <summary>The port of the Sentinel, once <see cref="StartSentinelAsync"/> started it.</summary>
    public int SentinelPort { get; private set; }

    /// <summary>The name the Sentinel watches the primary under.</summary>
    public const string ServiceName = "bellhop";

    /// <summary>The connection string through the Sentinel, which names the primary it watches.</summary>
    public string SentinelConnectionString =>
        $"127.0.0.1:{Text(SentinelPort)},serviceName={ServiceName},password={SecretScan.CanaryPassword}";

    /// <summary>The connection string that names both servers, so the client follows the primary between them.</summary>
    public string ConnectionString =>
        $"127.0.0.1:{Text(First)},127.0.0.1:{Text(Second)},password={SecretScan.CanaryPassword}";

    /// <summary>The connection string of the first server alone.</summary>
    public string FirstConnectionString => $"127.0.0.1:{Text(First)},password={SecretScan.CanaryPassword}";

    /// <summary>The port of the server that is the primary now.</summary>
    public int Primary { get; private set; }

    /// <summary>An admin connection (allowAdmin) to the server on <paramref name="port"/> alone.</summary>
    public IServer Admin(int port)
    {
        var admin = port == First ? _firstAdmin! : _secondAdmin!;
        return admin.GetServer(admin.GetEndPoints()[0]);
    }

    /// <summary>Database 0 of the server on <paramref name="port"/>, through its admin connection.</summary>
    public IDatabase AdminDatabase(int port) => (port == First ? _firstAdmin! : _secondAdmin!).GetDatabase(0);

    public async ValueTask InitializeAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        if (Environment.GetEnvironmentVariable(RedisServer.ConnectionVariable) is { Length: > 0 })
        {
            return;
        }

        var image = Environment.GetEnvironmentVariable(RedisServer.ImageVariable) is { Length: > 0 } configured ? configured : RedisServer.DefaultImage;
        First = RedisServer.FreePort();
        Second = RedisServer.FreePort();
        SentinelPort = RedisServer.FreePort();
        Primary = First;
        try
        {
            _container = (await Docker.RunAsync(
            [
                "run", "--detach", "--label", Docker.Label,
                "--publish", $"127.0.0.1:{Text(First)}:{Text(First)}", "--publish", $"127.0.0.1:{Text(Second)}:{Text(Second)}",
                "--publish", $"127.0.0.1:{Text(SentinelPort)}:{Text(SentinelPort)}",
                image, .. Flags(First), "--appendonly", "no",
            ],
            null,
            ct)).Trim();

            // The image's entrypoint starts the first server; the second runs beside it as its replica.
            // A directory of its own, so the two never write their append-only files over each other.
            await Docker.RunAsync(
                [
                    "exec", _container, "sh", "-c",
                    $"mkdir -p /data/second && $(command -v valkey-server || command -v redis-server) --port {Text(Second)} --dir /data/second --save '' --requirepass {SecretScan.CanaryPassword} " +
                    $"--masterauth {SecretScan.CanaryPassword} --appendonly no --replicaof 127.0.0.1 {Text(First)} --daemonize yes",
                ],
                null,
                ct);
            _firstAdmin = await ConnectAdminAsync(First, ct);
            _secondAdmin = await ConnectAdminAsync(Second, ct);
            await UntilReplicatedAsync(First, Second);
        }
        catch
        {
            await DisposeAsync();
            throw;
        }
    }

    /// <summary>Starts a Sentinel in the container that watches the primary, with a quorum of one.</summary>
    public async Task StartSentinelAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        string[] configuration =
        [
            $"port {Text(SentinelPort)}",
            "daemonize yes",
            $"requirepass {SecretScan.CanaryPassword}",
            "sentinel announce-ip 127.0.0.1",
            $"sentinel announce-port {Text(SentinelPort)}",
            $"sentinel monitor {ServiceName} 127.0.0.1 {Text(Primary)} 1",
            $"sentinel auth-pass {ServiceName} {SecretScan.CanaryPassword}",
            $"sentinel down-after-milliseconds {ServiceName} 5000",
            $"sentinel failover-timeout {ServiceName} 10000",
        ];
        await Docker.RunAsync(["exec", "-i", _container!, "sh", "-c", "cat > /tmp/sentinel.conf"], string.Join((char)10, configuration) + (char)10, ct);
        await Docker.RunAsync(
            ["exec", _container!, "sh", "-c", "$(command -v valkey-server || command -v redis-server) /tmp/sentinel.conf --sentinel"],
            null,
            ct);
        await Polling.UntilAsync(
            async () =>
            {
                try
                {
                    var reply = await SentinelAsync("SENTINEL", "REPLICAS", ServiceName);
                    return ((RedisResult[])reply!).Length == 1;
                }
                catch (Exception exception) when (exception is RedisException or TimeoutException)
                {
                    return false;
                }
            },
            "the Sentinel found the primary and its replica",
            TimeSpan.FromSeconds(60));
    }

    /// <summary>Asks the Sentinel to fail over, and waits until the replica is the primary and the old primary its synced replica.</summary>
    public async Task SentinelFailoverAsync()
    {
        var (from, to) = (Primary, Primary == First ? Second : First);
        await SentinelAsync("SENTINEL", "FAILOVER", ServiceName);
        Primary = to;
        await UntilReplicatedAsync(to, from);
        await ReconfigureAdminsAsync();
    }

    /// <summary>Sends a command to the Sentinel on a connection of its own.</summary>
    public async Task<RedisResult> SentinelAsync(string command, params object[] arguments)
    {
        var options = new ConfigurationOptions
        {
            EndPoints = { { "127.0.0.1", SentinelPort } },
            Password = SecretScan.CanaryPassword,
            CommandMap = CommandMap.Sentinel,
            AllowAdmin = true,
            AbortOnConnectFail = false,
            ClientName = RedisServer.AdminName,
        };
        await using var sentinel = await ConnectionMultiplexer.ConnectAsync(options);
        return await sentinel.GetServer(sentinel.GetEndPoints()[0]).ExecuteAsync(command, arguments);
    }

    /// <summary>Makes the replica the primary and the primary its replica, and waits until the new replica has synced.</summary>
    public async Task SwapRolesAsync()
    {
        var (from, to) = (Primary, Primary == First ? Second : First);
        await Admin(to).ExecuteAsync("REPLICAOF", "NO", "ONE");
        await Admin(from).ExecuteAsync("REPLICAOF", "127.0.0.1", Text(to));
        Primary = to;
        await UntilReplicatedAsync(to, from);
        await ReconfigureAdminsAsync();
    }

    /// <summary>Puts the first server back as the primary, with no append-only file and no maxmemory on either.</summary>
    public async Task ResetAsync()
    {
        if (!IsContainer)
        {
            return;
        }

        if (Primary != First)
        {
            await SwapRolesAsync();
        }

        foreach (var port in new[] { First, Second })
        {
            await Admin(port).ExecuteAsync("CONFIG", "SET", "appendonly", "no");
            await Admin(port).ExecuteAsync("CONFIG", "SET", "maxmemory", "0");
            await Admin(port).ExecuteAsync("CONFIG", "SET", "maxmemory-policy", "noeviction");
        }

        await AdminDatabase(First).ExecuteAsync("FLUSHALL");
    }

    // Each admin connection names one server alone, and learns its new role only when it looks again.
    private async Task ReconfigureAdminsAsync()
    {
        await _firstAdmin!.ConfigureAsync();
        await _secondAdmin!.ConfigureAsync();
    }

    /// <summary>What <paramref name="recorder"/>, a MONITOR of the server on <paramref name="port"/>, recorded so far, each line with its client's name.</summary>
    internal async Task<IReadOnlyList<AttributedLine>> RecordedAsync(MonitorRecorder recorder, int port)
    {
        var from = recorder.Count;
        var marker = $"bellhop-tests-sync-{Guid.NewGuid():N}";
        await Admin(port).ExecuteAsync("ECHO", marker);
        var end = await recorder.WaitForAsync(l => l.Command == "ECHO" && l.Arguments.Count == 2 && l.Arguments[1] == marker, from, TestContext.Current.CancellationToken);
        var known = (await Admin(port).ClientListAsync())
            .Where(c => c.Name is { Length: > 0 } && c.Address is System.Net.IPEndPoint)
            .ToDictionary(c => $"{((System.Net.IPEndPoint)c.Address!).Address}:{((System.Net.IPEndPoint)c.Address!).Port}", c => c.Name!, StringComparer.Ordinal);
        return RecordingChecks.Attribute(recorder.Range(0, end), known);
    }

    /// <summary>The INFO fields of the server on <paramref name="port"/>; of a field listed more than once, the first.</summary>
    /// <remarks>Redis 8 lists a <c>module</c> line for each module it loads.</remarks>
    public async Task<IReadOnlyDictionary<string, string>> InfoAsync(int port) =>
        (await Admin(port).InfoAsync()).SelectMany(g => g)
            .DistinctBy(p => p.Key, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(p => p.Key, p => p.Value, StringComparer.OrdinalIgnoreCase);

    public async ValueTask DisposeAsync()
    {
        foreach (var admin in new[] { _firstAdmin, _secondAdmin })
        {
            if (admin is not null)
            {
                await admin.DisposeAsync();
            }
        }

        (_firstAdmin, _secondAdmin) = (null, null);
        if (_container is not null)
        {
            await Docker.RemoveAsync(_container);
            _container = null;
        }
    }

    private static string Text(int port) => port.ToString(CultureInfo.InvariantCulture);

    private static string[] Flags(int port) =>
        ["--port", Text(port), "--save", "", "--requirepass", SecretScan.CanaryPassword, "--masterauth", SecretScan.CanaryPassword];

    private static async Task<ConnectionMultiplexer> ConnectAdminAsync(int port, CancellationToken ct)
    {
        var options = ConfigurationOptions.Parse($"127.0.0.1:{Text(port)},password={SecretScan.CanaryPassword}");
        options.AllowAdmin = true;
        options.AbortOnConnectFail = false;
        options.ClientName = RedisServer.AdminName;
        var admin = await ConnectionMultiplexer.ConnectAsync(options);
        await RedisServer.WaitUntilReadyAsync(admin, ct);
        return admin;
    }

    private async Task UntilReplicatedAsync(int primary, int replica) =>
        await Polling.UntilAsync(
            async () =>
            {
                // A failover closes the servers' client connections, the admin ones among them, until the client reconnects.
                IReadOnlyDictionary<string, string> up, down;
                try
                {
                    (up, down) = (await InfoAsync(primary), await InfoAsync(replica));
                }
                catch (Exception exception) when (exception is RedisConnectionException or RedisTimeoutException)
                {
                    return false;
                }

                return up.GetValueOrDefault("role") == "master" && up.GetValueOrDefault("connected_slaves") == "1"
                    && down.GetValueOrDefault("role") == "slave" && down.GetValueOrDefault("master_link_status") == "up";
            },
            $"the server on {Text(replica)} replicates the one on {Text(primary)}",
            TimeSpan.FromSeconds(60));
}
