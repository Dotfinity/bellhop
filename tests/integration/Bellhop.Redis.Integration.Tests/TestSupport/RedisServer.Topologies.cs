using System.Globalization;
using StackExchange.Redis;

namespace Bellhop.Redis.Tests.TestSupport;

/// <summary>The servers of a target other than one plain server: TLS, an ACL user, a Sentinel set or a Cluster.</summary>
/// <remarks>
/// Every server runs in one container of the suite's image, each on a port the host publishes under the same number, so
/// the addresses the servers announce, to each other, through the Sentinel and in the Cluster's slot map, also reach them
/// from the tests. The first server is the image's own, started by its entrypoint, which hands /data, where the
/// certificates are copied, to the server's user; the others start beside it.
/// </remarks>
public partial class RedisServer
{
    /// <summary>
    /// The variable StackExchange.Redis (3.4.35) reads, on a TLS connection given no certificate check of its own, for an
    /// issuer to trust beside the machine's: the throwaway authority, so every multiplexer of the run trusts the servers
    /// without each store and test being given a check.
    /// </summary>
    private const string _issuerPathVariable = "SERedis_IssuerCertPath";

    /// <summary>The name the Sentinel watches the primary under.</summary>
    public const string ServiceName = "bellhop";

    private const string _tlsDirectory = "/data/tls";
    private const int _clusterServers = 6;

    // The Cluster bus stays inside the container, on ports of its own: port + 10000, the default, may pass 65535.
    private const int _firstBusPort = 20000;

    private string _cli = "";

    private async Task StartTopologyAsync(CancellationToken ct)
    {
        if (Target.Tls)
        {
            _certificates = TestCertificates.Create();
            _issuerPathBefore = Environment.GetEnvironmentVariable(_issuerPathVariable);
            Environment.SetEnvironmentVariable(_issuerPathVariable, _certificates.AuthorityPath);
        }

        var (container, ports, data) = await StartTopologyContainerAsync(ct);
        _port = data[0];
        var server = (await Docker.RunAsync(["exec", container, "sh", "-c", "command -v valkey-server || command -v redis-server"], null, ct)).Trim();
        _cli = (await Docker.RunAsync(["exec", container, "sh", "-c", "command -v valkey-cli || command -v redis-cli"], null, ct)).Trim();
        for (var i = 1; i < data.Length; i++)
        {
            string[] replica = Target.Topology == RedisTopology.Sentinel ? ["--replicaof", "127.0.0.1", Text(data[0])] : [];
            await Docker.RunAsync(["exec", container, "mkdir", "-p", $"/data/n{Text(data[i])}"], null, ct);
            await Docker.RunAsync(
                ["exec", container, server, .. ServerArguments(data[i], i), "--dir", $"/data/n{Text(data[i])}", .. replica, "--daemonize", "yes"],
                null,
                ct);
        }

        foreach (var port in data)
        {
            await UntilCliAsync(port, ["PING"], o => o.Trim() == "PONG", $"the server on {Text(port)} answers");
        }

        var user = Target.Acl ? $",user={RedisAclGrants.User}" : "";
        var secrets = $",password={SecretScan.CanaryPassword}{(Target.Tls ? ",ssl=true" : "")}";
        _adminConnectionString = string.Join(',', data.Select(p => $"127.0.0.1:{Text(p)}")) + secrets;
        switch (Target.Topology)
        {
            case RedisTopology.Cluster:
                await CreateClusterAsync(data, ct);
                ConnectionString = string.Join(',', data.Select(p => $"127.0.0.1:{Text(p)}")) + user + secrets;
                break;
            case RedisTopology.Sentinel:
                await StartSentinelAsync(server, data[0], data[1], ports[2], ct);
                ConnectionString = $"127.0.0.1:{Text(ports[2])},serviceName={ServiceName}{user}{secrets}";
                break;
            default:
                ConnectionString = $"127.0.0.1:{Text(data[0])}{user}{secrets}";
                break;
        }
    }

    /// <summary>
    /// Creates and starts the container, with the certificates copied in; returns it, every port it publishes and those
    /// of its data servers.
    /// </summary>
    /// <remarks>
    /// The ports are free when chosen, but Docker binds them only at start, after the create and the copy, while other
    /// test processes choose theirs the same way: a start that fails is tried again on new ports.
    /// </remarks>
    private async Task<(string Container, int[] Ports, int[] Data)> StartTopologyContainerAsync(CancellationToken ct)
    {
        const int Attempts = 3;
        for (var attempt = 1; ; attempt++)
        {
            var servers = Target.Topology switch { RedisTopology.Cluster => _clusterServers, RedisTopology.Sentinel => 3, _ => 1 };
            var dataServers = Target.Topology == RedisTopology.Sentinel ? 2 : servers;
            var ports = FreePorts(servers + (Target.Tls ? dataServers : 0));
            var data = ports[..dataServers];
            _recorderPorts.Clear();
            if (Target.Tls)
            {
                for (var i = 0; i < dataServers; i++)
                {
                    _recorderPorts[data[i]] = ports[servers + i];
                }
            }

            var starting = false;
            try
            {
                _container = (await Docker.RunAsync(
                [
                    "create", "--rm", "--label", Docker.Label, .. ports.SelectMany(p => (string[])["--publish", $"127.0.0.1:{Text(p)}:{Text(p)}"]),
                    Image, .. ServerArguments(data[0], 0),
                ],
                null,
                ct)).Trim();
                if (_certificates is not null)
                {
                    await Docker.RunAsync(["cp", Path.Combine(_certificates.Directory, "."), $"{_container}:{_tlsDirectory}"], null, ct);
                }

                starting = true;
                await Docker.RunAsync(["start", _container], null, ct);
                return (_container, ports, data);
            }
            catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException)
            {
                if (_container is { } created)
                {
                    _container = null;
                    await Docker.RemoveAsync(created);
                }

                if (starting && attempt < Attempts)
                {
                    continue;
                }

                throw new InvalidOperationException(
                    $"The Redis tests need a server: set {ConnectionVariable} to a StackExchange.Redis connection string of a server " +
                    $"the tests may write to, or start Docker so the tests can run {Image}. {exception.Message}",
                    exception);
            }
        }
    }

    /// <summary>The arguments of the data server on <paramref name="port"/>, the <paramref name="index"/>th of the container.</summary>
    private string[] ServerArguments(int port, int index) =>
    [
        .. Target.Tls
            ?
            [
                "--port", Text(_recorderPorts[port]), "--tls-port", Text(port), "--tls-cert-file", $"{_tlsDirectory}/{TestCertificates.CertificateFile}",
                "--tls-key-file", $"{_tlsDirectory}/{TestCertificates.KeyFile}", "--tls-ca-cert-file", $"{_tlsDirectory}/{TestCertificates.AuthorityFile}",
                "--tls-auth-clients", "no", "--tls-replication", "yes",
            ]
            : (string[])["--port", Text(port)],
        "--save", "", "--appendonly", "no", "--requirepass", SecretScan.CanaryPassword, "--masterauth", SecretScan.CanaryPassword,
        .. Target.Topology == RedisTopology.Cluster
            ?
            [
                "--cluster-enabled", "yes", "--cluster-config-file", $"nodes-{Text(port)}.conf", "--cluster-node-timeout", "5000",
                "--cluster-announce-ip", "127.0.0.1", "--cluster-port", Text(_firstBusPort + index), .. Target.Tls ? ["--tls-cluster", "yes"] : (string[])[],
            ]
            : (string[])[],
    ];

    private async Task CreateClusterAsync(int[] ports, CancellationToken ct)
    {
        await CliAsync(null, ["--cluster", "create", .. ports.Select(p => $"127.0.0.1:{Text(p)}"), "--cluster-replicas", "1", "--cluster-yes"], ct);
        foreach (var port in ports)
        {
            await UntilCliAsync(
                port,
                ["CLUSTER", "INFO"],
                o => o.Contains("cluster_state:ok", StringComparison.Ordinal) && o.Contains("cluster_slots_ok:16384", StringComparison.Ordinal),
                $"the Cluster server on {Text(port)} reports every slot served");
        }
    }

    private async Task StartSentinelAsync(string server, int primary, int replica, int sentinel, CancellationToken ct)
    {
        List<string> configuration =
        [
            "daemonize yes",
            "dir /tmp",
            $"requirepass {SecretScan.CanaryPassword}",
            "sentinel announce-ip 127.0.0.1",
            $"sentinel announce-port {Text(sentinel)}",
            $"sentinel monitor {ServiceName} 127.0.0.1 {Text(primary)} 1",
            $"sentinel auth-pass {ServiceName} {SecretScan.CanaryPassword}",
            $"sentinel down-after-milliseconds {ServiceName} 5000",
            $"sentinel failover-timeout {ServiceName} 10000",
        ];
        configuration.AddRange(Target.Tls
            ?
            [
                "port 0", $"tls-port {Text(sentinel)}", $"tls-cert-file {_tlsDirectory}/{TestCertificates.CertificateFile}",
                $"tls-key-file {_tlsDirectory}/{TestCertificates.KeyFile}", $"tls-ca-cert-file {_tlsDirectory}/{TestCertificates.AuthorityFile}",
                "tls-auth-clients no", "tls-replication yes",
            ]
            : [$"port {Text(sentinel)}"]);

        // The Sentinel rewrites its configuration file, so it is one of its own.
        await Docker.RunAsync(["exec", "-i", _container!, "sh", "-c", "cat > /data/sentinel.conf"], string.Join((char)10, configuration) + (char)10, ct);
        await Docker.RunAsync(["exec", _container!, server, "/data/sentinel.conf", "--sentinel"], null, ct);
        await UntilCliAsync(replica, ["INFO", "replication"], o => o.Contains("master_link_status:up", StringComparison.Ordinal), "the replica replicates the primary");
        await UntilCliAsync(
            sentinel, ["SENTINEL", "REPLICAS", ServiceName], o => o.Contains(Text(replica), StringComparison.Ordinal), "the Sentinel found the primary and its replica");
        _sentinelOptions = new ConfigurationOptions
        {
            EndPoints = { { "127.0.0.1", sentinel } },
            Password = SecretScan.CanaryPassword,
            Ssl = Target.Tls,
            CommandMap = CommandMap.Sentinel,
            AllowAdmin = true,
            AbortOnConnectFail = false,
            ClientName = AdminName,
        };
    }

    /// <summary>Runs the container's CLI on the default user against the server on <paramref name="port"/>, or none.</summary>
    private Task<string> CliAsync(int? port, IReadOnlyList<string> arguments, CancellationToken ct) =>
        Docker.RunAsync(
        [
            "exec", _container!, _cli,
            .. Target.Tls ? ["--tls", "--cacert", $"{_tlsDirectory}/{TestCertificates.AuthorityFile}"] : (string[])[],
            "--no-auth-warning", "-a", SecretScan.CanaryPassword, .. port is { } p ? ["-h", "127.0.0.1", "-p", Text(p)] : (string[])[], .. arguments,
        ],
        null,
        ct);

    /// <summary>
    /// Runs the CLI against the server on <paramref name="port"/> until its output satisfies <paramref name="answered"/>,
    /// for up to a minute. A failure, as while a server is still starting, is tried again; a timeout names the last
    /// failure after the CLI last answered, so a wrong TLS or CLI argument shows as itself rather than as the timeout alone.
    /// </summary>
    private async Task UntilCliAsync(int port, string[] arguments, Func<string, bool> answered, string what)
    {
        string? failure = null;
        try
        {
            await Polling.UntilAsync(
                async () =>
                {
                    try
                    {
                        var output = await CliAsync(port, arguments, TestContext.Current.CancellationToken);
                        failure = null;
                        return answered(output);
                    }
                    catch (InvalidOperationException exception)
                    {
                        failure = exception.Message;
                        return false;
                    }
                },
                what,
                TimeSpan.FromSeconds(60));
        }
        catch (TimeoutException timeout) when (failure is not null)
        {
            throw new TimeoutException($"{timeout.Message} The CLI last failed: {failure}", timeout);
        }
    }

    private static int[] FreePorts(int count)
    {
        var ports = new HashSet<int>();
        while (ports.Count < count)
        {
            ports.Add(FreePort());
        }

        return [.. ports];
    }

    private static string Text(int port) => port.ToString(CultureInfo.InvariantCulture);
}
