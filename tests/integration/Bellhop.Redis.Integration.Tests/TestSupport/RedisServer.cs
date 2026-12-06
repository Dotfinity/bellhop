using System.Globalization;
using System.Net;
using System.Net.Sockets;
using Bellhop.Redis.Tests.TestSupport;
using StackExchange.Redis;

[assembly: AssemblyFixture(typeof(RedisServer))]

namespace Bellhop.Redis.Tests.TestSupport;

/// <summary>
/// The Redis server the suite runs against: the one <see cref="ConnectionVariable"/> names, or else a throwaway
/// container of <see cref="ImageVariable"/> (<see cref="DefaultImage"/> when unset) that Docker starts for the run and
/// removes after it. CI runs the suite once on Redis 7.2 and once on Valkey 8.1 by setting the image.
/// <see cref="RedisTarget"/>'s variables choose a Sentinel set or a Cluster instead of one server, TLS, and an ACL user
/// for the stores; <see cref="Description"/> says what the run targets.
/// </summary>
/// <remarks>
/// <para>
/// The container keeps nothing on disk and its password is the suite's canary secret, so the secret scan catches a log
/// or start failure that leaks the connection string. A recorder on MONITOR records every command the server receives
/// for the whole run, which <see cref="RedisTestScope"/> checks after each test; with <see cref="RedisTarget.Monitor"/>
/// off, for a server that refuses MONITOR, there is none, and the tests that read the recording skip.
/// </para>
/// <para>
/// On a Sentinel set or a Cluster, the server the admin connection inspects (<see cref="AdminServer"/>) and the recorder
/// watches is the one that holds every key of the suite's stores: the primary, or on a Cluster the primary that owns the
/// slot of the hash tag every store key carries.
/// </para>
/// <para>
/// Tests share the server: each works under a key prefix of its own, and the tests that need the default prefix, or
/// change the whole server, run alone in <see cref="ServerWideTests"/>.
/// </para>
/// </remarks>
public partial class RedisServer : IAsyncLifetime
{
    public const string ConnectionVariable = "BELLHOP_REDIS";
    public const string ImageVariable = "BELLHOP_REDIS_IMAGE";
    public const string DefaultImage = "redis:7.2.17-alpine";

    /// <summary>The client name of the suite's own admin connection, whose commands the checks never count as a store's.</summary>
    public const string AdminName = "bellhop-tests-admin";

    /// <summary>The key whose slot holds every key of a store: the hash tag they all carry.</summary>
    private const string _routeKey = "{_shared}";

    private readonly bool _dedicated;
    private readonly bool _records;
    private readonly string? _image;
    private string? _container;
    private ConnectionMultiplexer? _admin;
    private IServer? _adminServer;
    private MonitorRecorder? _recorder;
    private TestCertificates? _certificates;
    private string? _issuerPathBefore;
    private string _adminConnectionString = "";
    private ConfigurationOptions? _sentinelOptions;
    private int _port;

    /// <summary>
    /// The plain port each TLS server the suite starts also listens on, by its TLS port, for the MONITOR recorder alone.
    /// Redis 7.2.17 fails its own retried TLS write to a client that reads slower than it writes ("SSL routines::bad
    /// length": the retry is shorter than the write that would block) and drops the connection mid-record, which stops
    /// the recording; the recorder, reading every command of a run through Docker's port proxy, is such a client.
    /// The stores still connect over TLS.
    /// </summary>
    private readonly Dictionary<int, int> _recorderPorts = [];
    private bool _stopped;
    private readonly List<int> _openScopes = [];
    private readonly Lock _scopes = new();

    public RedisServer()
        : this(dedicated: false)
    {
    }

    /// <param name="dedicated">True for a container of the test class's own, which it may restart; never the given server.</param>
    /// <param name="image">
    /// The image of a dedicated container that must run that server whatever the suite runs on: started even when the
    /// suite was given a server. The suite's image when null.
    /// </param>
    /// <param name="records">
    /// False for a dedicated server whose class records only some of what it sends, on recorders of its own: MONITOR would
    /// otherwise hold every command of a large seed.
    /// </param>
    protected RedisServer(bool dedicated, string? image = null, bool records = true)
    {
        _dedicated = dedicated;
        _image = image;
        _records = records;
    }

    /// <summary>
    /// The stores' connection string, without a client name: through the Sentinel on a Sentinel set, every server on a
    /// Cluster, and as the ACL user when <see cref="RedisTarget.Acl"/> is on.
    /// </summary>
    public string ConnectionString { get; private set; } = "";

    /// <summary>What the environment chose; a dedicated server is always <see cref="RedisTarget.Plain"/>.</summary>
    public RedisTarget Target { get; private set; } = RedisTarget.Plain;

    /// <summary>What the run targets: the server and its version, topology, TLS, the stores' user and the recording.</summary>
    public string Description { get; private set; } = "";

    /// <summary>Whether a MONITOR recorder records the run.</summary>
    public bool Records => _recorder is not null;

    /// <summary>The server's software and version, as INFO server gives them, such as "redis 7.2.17" or "valkey 8.1.4".</summary>
    public string Software { get; private set; } = "";

    /// <summary>Whether the suite started the server in a container of its own, rather than using the one it was given.</summary>
    public bool IsContainer => _container is not null;

    /// <summary>The container the suite started, for docker exec; null for a server it was given.</summary>
    internal string? Container => _container;

    /// <summary>The suite's admin connection (allowAdmin), for setup, inspection and SCAN; never a store's.</summary>
    public ConnectionMultiplexer Admin => _admin!;

    /// <summary>Database 0 through the admin connection.</summary>
    public IDatabase AdminDatabase => Admin.GetDatabase(0);

    /// <summary>The server that holds the stores' keys, through the admin connection.</summary>
    public IServer AdminServer => _adminServer ?? Admin.GetServer(Admin.GetEndPoints()[0]);

    internal MonitorRecorder Recorder => _recorder ?? throw new InvalidOperationException(NotRecorded);

    /// <summary>Why a test that reads the recording skips when there is none.</summary>
    internal static string NotRecorded =>
        $"The run has no MONITOR recording ({RedisTarget.MonitorVariable}=0, for a server that refuses MONITOR), and this test reads it.";

    public async ValueTask InitializeAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        Target = _dedicated ? RedisTarget.Plain : RedisTarget.FromEnvironment();
        if (!_dedicated && Environment.GetEnvironmentVariable(ConnectionVariable) is { Length: > 0 } given)
        {
            if (Target.Tls || Target.Acl)
            {
                throw new InvalidOperationException(
                    $"{RedisTarget.TlsVariable} and {RedisTarget.AclVariable} set up the servers the suite starts; for the server " +
                    $"{ConnectionVariable} names, put ssl=true and the user in its connection string instead.");
            }

            ConnectionString = given;
            _adminConnectionString = given;
        }
        else if (_dedicated && _image is null && Environment.GetEnvironmentVariable(ConnectionVariable) is { Length: > 0 })
        {
            // A server the suite was given is never restarted; the tests that need it skip.
            return;
        }

        try
        {
            if (ConnectionString.Length == 0)
            {
                await StartContainerAsync(ct);
            }

            _admin = await ConnectAdminAsync(ct);
            _adminServer = await FindAdminServerAsync();
            if (Target.Acl)
            {
                await SetUserAsync(RedisAclGrants.User, SecretScan.CanaryPassword, RedisAclGrants.DataServerRules(Target.Topology), RedisAclGrants.SentinelRules);
            }

            if (Target.Monitor && _records)
            {
                _recorder = await StartRecorderAsync(ct);
            }

            var info = await AdminServer.InfoAsync("server");
            var server = info.SelectMany(g => g).ToDictionary(p => p.Key, p => p.Value, StringComparer.OrdinalIgnoreCase);
            Software = server.TryGetValue("server_name", out var name) && server.TryGetValue("valkey_version", out var valkey)
                ? $"{name} {valkey}"
                : $"redis {server.GetValueOrDefault("redis_version")}";
            Description = Describe();
            if (!_dedicated)
            {
                TestContext.Current.SendDiagnosticMessage("Redis target: {0}", Description);
            }
        }
        catch (Exception exception)
        {
            // A fixture that fails to start may never be disposed: nothing it started is left running. The start failure
            // stays the one reported, with the cleanup's own failure beside it.
            try
            {
                await DisposeAsync();
            }
            catch (Exception cleanup)
            {
                throw new AggregateException($"The Redis server for the tests did not start: {exception.Message}", exception, cleanup);
            }

            throw;
        }
    }

    /// <summary>
    /// Sends a marker from the admin connection and waits until the recorder has it, so every command that completed
    /// before the call is in the recording; returns the recorder's count after the marker. Skips the test when the run
    /// has no recording.
    /// </summary>
    public Task<int> SyncAsync()
    {
        if (_recorder is null)
        {
            Assert.Skip(NotRecorded);
        }

        return SyncAsync(_recorder);
    }

    /// <summary>
    /// Creates or replaces <paramref name="user"/> on every data server with the password and <paramref name="rules"/>
    /// (ACL SETUSER rules), and on the Sentinel of a Sentinel set with every command, so a store can connect as it on
    /// any topology. <see cref="DeleteUserAsync"/> removes it.
    /// </summary>
    public Task SetUserAsync(string user, string password, params string[] rules) =>
        SetUserAsync(user, password, rules, ["allchannels", "+@all"], reset: false);

    /// <summary>Removes <paramref name="user"/> from every data server and the Sentinel.</summary>
    public async Task DeleteUserAsync(string user)
    {
        foreach (var server in Admin.GetServers())
        {
            await server.ExecuteAsync("ACL", "DELUSER", user);
        }

        if (_sentinelOptions is not null)
        {
            await SentinelAsync("ACL", "DELUSER", user);
        }
    }

    /// <summary>Registers a scope that reads the recording from now on; returns where its lines start.</summary>
    internal int OpenScope()
    {
        lock (_scopes)
        {
            var start = _recorder?.Count ?? 0;
            _openScopes.Add(start);
            return start;
        }
    }

    /// <summary>The scope is done: the lines before every open scope's start are dropped.</summary>
    internal void CloseScope(int start)
    {
        lock (_scopes)
        {
            _openScopes.Remove(start);
            _recorder?.TrimBefore(_openScopes.Count == 0 ? _recorder.Count : _openScopes.Min());
        }
    }

    /// <summary>The scope reads the new recorder of a restarted server from its start.</summary>
    internal int ReopenScope(int start)
    {
        lock (_scopes)
        {
            _openScopes.Remove(start);
            _openScopes.Add(0);
            return 0;
        }
    }

    /// <summary>The server's clock in microseconds since the Unix epoch, read with TIME.</summary>
    public async Task<long> ServerMicrosecondsAsync()
    {
        var parts = (RedisResult[])(await AdminServer.ExecuteAsync("TIME"))!;
        return (long.Parse((string)parts[0]!, CultureInfo.InvariantCulture) * 1_000_000) + long.Parse((string)parts[1]!, CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Restarts the container, which empties the server (it keeps nothing on disk) and its script cache, and starts a new
    /// recorder, as MONITOR ends with its connection. Only a dedicated server restarts.
    /// </summary>
    protected async Task RestartContainerAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        if (!_dedicated || _container is null)
        {
            throw new InvalidOperationException("Only a dedicated container restarts.");
        }

        await _recorder!.DisposeAsync();
        await Docker.RunAsync(["restart", "--time", "0", _container], null, ct);
        await WaitUntilReadyAsync(_admin!, ct);
        _recorder = await StartRecorderAsync(ct);
    }

    /// <summary>
    /// Stops the container, as an outage does: connections to it fail until <see cref="StartStoppedContainerAsync"/>. The
    /// recorder ends with it, keeping what it recorded. Only a dedicated server stops.
    /// </summary>
    protected async Task StopContainerAsync()
    {
        if (!_dedicated || _container is null)
        {
            throw new InvalidOperationException("Only a dedicated container stops.");
        }

        await _recorder!.DisposeAsync();
        _stopped = true;
        await Docker.RunAsync(["stop", "--time", "0", _container], null, TestContext.Current.CancellationToken);
    }

    /// <summary>
    /// Starts the stopped container again, empty, on the same port, and starts a new recorder, as
    /// <see cref="RestartContainerAsync"/> does.
    /// </summary>
    protected async Task StartStoppedContainerAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        if (!_dedicated || _container is null)
        {
            throw new InvalidOperationException("Only a dedicated container stops and starts again.");
        }

        await Docker.RunAsync(["start", _container], null, ct);
        await WaitUntilReadyAsync(_admin!, ct);
        _recorder = await StartRecorderAsync(ct);
        _stopped = false;
    }

    public async ValueTask DisposeAsync()
    {
        // Each step runs whatever the one before it threw: a container left behind holds up to six servers, and the
        // certificates' directory holds the servers' private key.
        try
        {
            try
            {
                // A stopped server's recorder ended with it.
                if (_recorder is { } recorder && !_stopped)
                {
                    _recorder = null;
                    await recorder.DisposeAsync();
                }
            }
            finally
            {
                if (_admin is { } admin)
                {
                    _admin = null;
                    await admin.DisposeAsync();
                }
            }
        }
        finally
        {
            try
            {
                if (_container is { } container)
                {
                    _container = null;
                    await Docker.RemoveAsync(container);
                }
            }
            finally
            {
                if (_certificates is { } certificates)
                {
                    _certificates = null;
                    Environment.SetEnvironmentVariable(_issuerPathVariable, _issuerPathBefore);
                    certificates.Dispose();
                }

                GC.SuppressFinalize(this);
            }
        }
    }

    private async Task<int> SyncAsync(MonitorRecorder recorder)
    {
        var from = recorder.Count;
        var marker = $"bellhop-tests-sync-{Guid.NewGuid():N}";
        await AdminServer.ExecuteAsync("ECHO", marker);
        return await recorder.WaitForAsync(l => l.Command == "ECHO" && l.Arguments.Count == 2 && l.Arguments[1] == marker, from, TestContext.Current.CancellationToken);
    }

    private string Image => _image ?? (Environment.GetEnvironmentVariable(ImageVariable) is { Length: > 0 } configured ? configured : DefaultImage);

    private async Task StartContainerAsync(CancellationToken ct)
    {
        if (Target.Topology != RedisTopology.Standalone || Target.Tls || Target.Acl)
        {
            await StartTopologyAsync(ct);
            return;
        }

        ConnectionString = await StartServerContainerAsync(ct);
        _adminConnectionString = ConnectionString;
    }

    private async Task<string> StartServerContainerAsync(CancellationToken ct)
    {
        var image = Image;

        // A dedicated server keeps its port across a restart, so it is chosen here rather than by Docker.
        _port = _dedicated ? FreePort() : 0;
        var publish = _dedicated ? $"127.0.0.1:{_port}:6379" : "127.0.0.1::6379";
        string started;
        try
        {
            List<string> arguments = ["run", "--detach", "--label", Docker.Label, "--publish", publish];
            if (!_dedicated)
            {
                arguments.Insert(2, "--rm");
            }

            // The image's entrypoint runs its server with these: no snapshot, no append-only file, the canary password.
            arguments.AddRange([image, "--save", "", "--appendonly", "no", "--requirepass", SecretScan.CanaryPassword]);
            started = await Docker.RunAsync(arguments, null, ct);
        }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            throw new InvalidOperationException(
                $"The Redis tests need a server: set {ConnectionVariable} to a StackExchange.Redis connection string of a server " +
                $"the tests may write to, or start Docker so the tests can run {image}. {exception.Message}",
                exception);
        }

        _container = started.Trim();
        if (!_dedicated)
        {
            var port = (await Docker.RunAsync(["port", _container, "6379/tcp"], null, ct)).Split('\n')[0].Trim();
            _port = int.Parse(port[(port.LastIndexOf(':') + 1)..], CultureInfo.InvariantCulture);
        }

        return $"127.0.0.1:{_port.ToString(CultureInfo.InvariantCulture)},password={SecretScan.CanaryPassword}";
    }

    private async Task<ConnectionMultiplexer> ConnectAdminAsync(CancellationToken ct)
    {
        var options = ConfigurationOptions.Parse(_adminConnectionString);
        options.AllowAdmin = true;
        options.ClientName = AdminName;
        options.AbortOnConnectFail = false;
        var admin = await ConnectionMultiplexer.ConnectAsync(options);
        await WaitUntilReadyAsync(admin, ct);
        return admin;
    }

    private async Task<MonitorRecorder> StartRecorderAsync(CancellationToken ct)
    {
        var options = ConfigurationOptions.Parse(_adminConnectionString);
        var (host, port) = AdminServer.EndPoint switch
        {
            DnsEndPoint dns => (dns.Host, dns.Port),
            IPEndPoint ip => (ip.Address.ToString(), ip.Port),
            var other => throw new InvalidOperationException($"The recorder cannot reach {other}."),
        };
        if (_recorderPorts.TryGetValue(port, out var plain))
        {
            port = plain;
        }

        (string, System.Net.Security.RemoteCertificateValidationCallback?)? tls = options.Ssl && plain == 0
            ? (options.SslHost ?? host, _certificates is { } certificates ? certificates.Validate : null)
            : null;
        var recorder = await MonitorRecorder.StartAsync(host, port == 0 ? 6379 : port, options.User, options.Password, tls, ct);
        await SyncAsync(recorder);
        return recorder;
    }

    /// <summary>
    /// The server that holds the stores' keys: on a Cluster the primary that owns the slot of their hash tag, on a Sentinel
    /// set the primary, else the first server of the admin connection, as before topologies were chosen.
    /// </summary>
    private async Task<IServer?> FindAdminServerAsync()
    {
        switch (Target.Topology)
        {
            case RedisTopology.Cluster:
                IServer? owner = null;
                await Polling.UntilAsync(
                    () =>
                    {
                        owner = Admin.GetServer((RedisKey)_routeKey);
                        return Task.FromResult(owner is { IsConnected: true, IsReplica: false } && Admin.GetServers().All(s => s.IsConnected));
                    },
                    "the admin connection knows the Cluster's servers and the primary that owns the stores' slot",
                    TimeSpan.FromSeconds(60));
                return owner;
            case RedisTopology.Sentinel:
                IServer? primary = null;
                await Polling.UntilAsync(
                    () =>
                    {
                        primary = Admin.GetServers().FirstOrDefault(s => s is { IsConnected: true, IsReplica: false });
                        return Task.FromResult(primary is not null && Admin.GetServers().All(s => s.IsConnected));
                    },
                    "the admin connection knows the primary and its replica",
                    TimeSpan.FromSeconds(60));
                return primary;
            default:
                return null;
        }
    }

    /// <summary>
    /// Creates or replaces the user on every data server with <paramref name="rules"/>, and on the Sentinel, when there
    /// is one, with <paramref name="sentinelRules"/>.
    /// </summary>
    /// <param name="reset">Whether the user starts from nothing (ACL SETUSER's reset) rather than from what it had.</param>
    private async Task SetUserAsync(string user, string password, IReadOnlyList<string> rules, IReadOnlyList<string> sentinelRules, bool reset = true)
    {
        object[] Arguments(IReadOnlyList<string> granted)
        {
            List<object> arguments = ["SETUSER", user];
            if (reset)
            {
                arguments.Add("reset");
            }

            arguments.AddRange(["on", ">" + password, .. granted]);
            return [.. arguments];
        }

        foreach (var server in Admin.GetServers())
        {
            await server.ExecuteAsync("ACL", Arguments(rules));
        }

        if (_sentinelOptions is not null)
        {
            await SentinelAsync("ACL", Arguments(sentinelRules));
        }
    }

    /// <summary>Sends a command to the Sentinel, on the default user, on a connection of its own.</summary>
    internal async Task<RedisResult> SentinelAsync(string command, params object[] arguments)
    {
        await using var sentinel = await ConnectionMultiplexer.ConnectAsync(_sentinelOptions!.Clone());
        return await sentinel.GetServer(sentinel.GetEndPoints()[0]).ExecuteAsync(command, arguments);
    }

    private string Describe()
    {
        var options = ConfigurationOptions.Parse(ConnectionString);
        var source = IsContainer ? $"image {Image}" : $"the server {ConnectionVariable} names";
        return $"{Software} ({source}), {Target.Topology.ToString().ToLowerInvariant()}, TLS {(options.Ssl ? "on" : "off")}, " +
            $"stores as the user {options.User ?? "default"}, MONITOR {(Records ? "on" : "off")}";
    }

    // The container's server takes a moment to accept connections after Docker reports it started.
    internal static async Task WaitUntilReadyAsync(ConnectionMultiplexer admin, CancellationToken ct)
    {
        Exception? last = null;
        for (var attempt = 0; attempt < 240; attempt++)
        {
            try
            {
                await admin.GetDatabase(0).PingAsync();
                return;
            }
            catch (Exception exception) when (exception is RedisException or TimeoutException)
            {
                last = exception;
                await Task.Delay(250, ct);
            }
        }

        throw new InvalidOperationException("The Redis server for the tests did not accept connections within a minute.", last);
    }

    internal static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }
}
