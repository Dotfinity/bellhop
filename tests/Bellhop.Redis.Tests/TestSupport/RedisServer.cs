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
/// </summary>
/// <remarks>
/// <para>
/// The container keeps nothing on disk and its password is the suite's canary secret, so the secret scan catches a log
/// or start failure that leaks the connection string. A recorder on MONITOR records every command the server receives
/// for the whole run, which <see cref="RedisTestScope"/> checks after each test.
/// </para>
/// <para>
/// Tests share the server: each works under a key prefix of its own, and the tests that need the default prefix, or
/// change the whole server, run alone in <see cref="ServerWideTests"/>.
/// </para>
/// </remarks>
public class RedisServer : IAsyncLifetime
{
    public const string ConnectionVariable = "BELLHOP_REDIS";
    public const string ImageVariable = "BELLHOP_REDIS_IMAGE";
    public const string DefaultImage = "redis:7.2.17-alpine";

    /// <summary>The client name of the suite's own admin connection, whose commands the checks never count as a store's.</summary>
    public const string AdminName = "bellhop-tests-admin";

    private readonly bool _dedicated;
    private readonly string? _image;
    private string? _container;
    private ConnectionMultiplexer? _admin;
    private MonitorRecorder? _recorder;
    private int _port;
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
    protected RedisServer(bool dedicated, string? image = null)
    {
        _dedicated = dedicated;
        _image = image;
    }

    /// <summary>The connection string of the server, without a client name.</summary>
    public string ConnectionString { get; private set; } = "";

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

    /// <summary>The server, through the admin connection.</summary>
    public IServer AdminServer => Admin.GetServer(Admin.GetEndPoints()[0]);

    internal MonitorRecorder Recorder => _recorder!;

    public async ValueTask InitializeAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        if (!_dedicated && Environment.GetEnvironmentVariable(ConnectionVariable) is { Length: > 0 } given)
        {
            ConnectionString = given;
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
                ConnectionString = await StartContainerAsync(ct);
            }

            _admin = await ConnectAdminAsync(ct);
            _recorder = await StartRecorderAsync(ct);
            var info = await AdminServer.InfoAsync("server");
            var server = info.SelectMany(g => g).ToDictionary(p => p.Key, p => p.Value, StringComparer.OrdinalIgnoreCase);
            Software = server.TryGetValue("server_name", out var name) && server.TryGetValue("valkey_version", out var valkey)
                ? $"{name} {valkey}"
                : $"redis {server.GetValueOrDefault("redis_version")}";
        }
        catch
        {
            // A fixture that fails to start may never be disposed: nothing it started is left running.
            await DisposeAsync();
            throw;
        }
    }

    /// <summary>
    /// Sends a marker from the admin connection and waits until the recorder has it, so every command that completed
    /// before the call is in the recording; returns the recorder's count after the marker.
    /// </summary>
    public Task<int> SyncAsync() => SyncAsync(Recorder);

    /// <summary>Registers a scope that reads the recording from now on; returns where its lines start.</summary>
    internal int OpenScope()
    {
        lock (_scopes)
        {
            var start = Recorder.Count;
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
            Recorder.TrimBefore(_openScopes.Count == 0 ? Recorder.Count : _openScopes.Min());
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
        // A stopped server's recorder ended with it.
        if (_recorder is not null && !_stopped)
        {
            await _recorder.DisposeAsync();
            _recorder = null;
        }

        if (_admin is not null)
        {
            await _admin.DisposeAsync();
            _admin = null;
        }

        if (_container is not null)
        {
            await Docker.RemoveAsync(_container);
            _container = null;
        }

        GC.SuppressFinalize(this);
    }

    private async Task<int> SyncAsync(MonitorRecorder recorder)
    {
        var from = recorder.Count;
        var marker = $"bellhop-tests-sync-{Guid.NewGuid():N}";
        await AdminDatabase.ExecuteAsync("ECHO", marker);
        return await recorder.WaitForAsync(l => l.Command == "ECHO" && l.Arguments.Count == 2 && l.Arguments[1] == marker, from, TestContext.Current.CancellationToken);
    }

    private async Task<string> StartContainerAsync(CancellationToken ct)
    {
        var image = _image ?? (Environment.GetEnvironmentVariable(ImageVariable) is { Length: > 0 } configured ? configured : DefaultImage);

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
        var options = ConfigurationOptions.Parse(ConnectionString);
        options.AllowAdmin = true;
        options.ClientName = AdminName;
        options.AbortOnConnectFail = false;
        var admin = await ConnectionMultiplexer.ConnectAsync(options);
        await WaitUntilReadyAsync(admin, ct);
        return admin;
    }

    private async Task<MonitorRecorder> StartRecorderAsync(CancellationToken ct)
    {
        var options = ConfigurationOptions.Parse(ConnectionString);
        var (host, port) = options.EndPoints[0] switch
        {
            DnsEndPoint dns => (dns.Host, dns.Port),
            IPEndPoint ip => (ip.Address.ToString(), ip.Port),
            var other => throw new InvalidOperationException($"The recorder cannot reach {other}."),
        };
        var recorder = await MonitorRecorder.StartAsync(host, port == 0 ? 6379 : port, options.Password, ct);
        await SyncAsync(recorder);
        return recorder;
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
