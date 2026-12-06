using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Npgsql;

namespace Bellhop.Acceptance.Tests.TestSupport;

/// <summary>
/// A PostgreSQL server in a Docker container of the test's own, whose clock the test can move: libfaketime is preloaded
/// into every PostgreSQL process and reads its offset from a file in the container, so now() and clock_timestamp() move
/// while the machine's clock, and so every node's, stay as they are. The test can also stop the container and start it
/// again on the same port, with its data. Disposing it removes the container and its volume.
/// </summary>
/// <remarks>
/// The image is <see cref="DefaultImage"/>, or BELLHOP_POSTGRES_IMAGE, with libfaketime added by Apps/Postgres/Dockerfile.
/// The password is random for each container; the tests check that no node ever writes it.
/// </remarks>
internal sealed partial class ClockedPostgres : IAsyncDisposable
{
    public const string DefaultImage = "postgres:18-alpine";

    private const string _image = "bellhop-acceptance-postgres:local";
    private const string _user = "tester";
    private const string _offsetFile = "/var/lib/postgresql/faketime.rc";

    private static readonly SemaphoreSlim _imageBuild = new(1, 1);
    private static bool _imageBuilt;

    private ClockedPostgres(string container, int port, string password)
    {
        Container = container;
        Port = port;
        Password = password;
    }

    public string Container { get; }

    public int Port { get; }

    // The pools this server's connections opened in the test process, cleared when it goes; other clusters keep theirs.
    private HashSet<string> Pooled { get; } = new(StringComparer.Ordinal);

    public string Password { get; }

    public static string BaseImage => Environment.GetEnvironmentVariable("BELLHOP_POSTGRES_IMAGE") is { Length: > 0 } image ? image : DefaultImage;

    /// <summary>Starts a new container and waits until it accepts connections.</summary>
    public static async Task<ClockedPostgres> StartAsync()
    {
        await BuildImageAsync();
        var password = "acceptance-pw-" + RandomNumberGenerator.GetHexString(16, lowercase: true);
        var server = new ClockedPostgres($"bellhop-acceptance-{Guid.NewGuid():N}"[..31], FreePort(), password);
        try
        {
            await DockerAsync(
                new Dictionary<string, string> { ["POSTGRES_PASSWORD"] = password },
                "run", "--detach",
                "--name", server.Container,
                "--label", "bellhop-tests=acceptance",
                "--publish", $"127.0.0.1:{server.Port}:5432",
                "--env", $"POSTGRES_USER={_user}",
                // Named only: docker reads the value from its own environment, so it is on no command line or message.
            "--env", "POSTGRES_PASSWORD",
                "--env", "LD_PRELOAD=/usr/lib/faketime/libfaketime.so.1",
                "--env", $"FAKETIME_TIMESTAMP_FILE={_offsetFile}",
                // Read the offset at every clock read, so a change applies at once to every PostgreSQL process.
                "--env", "FAKETIME_NO_CACHE=1",
                // Only the wall clock moves: PostgreSQL's timeouts and waits run on the monotonic clock, as on a host whose
                // clock is set wrong.
                "--env", "FAKETIME_DONT_FAKE_MONOTONIC=1",
                "--env", "FAKETIME_DISABLE_SHM=1",
                _image,
                "-c", "max_connections=300",
                "-c", "fsync=off");
            await server.WaitUntilReadyAsync();
            await server.RequireMachineClockAsync();
        }
        catch
        {
            await server.DisposeAsync();
            throw;
        }

        return server;
    }

    /// <summary>A connection string for <paramref name="database"/>.</summary>
    public string ConnectionString(string database = "postgres")
    {
        var connectionString = new NpgsqlConnectionStringBuilder
        {
            Host = "127.0.0.1",
            Port = Port,
            Database = database,
            Username = _user,
            Password = Password,
            Timeout = 5,
        }.ConnectionString;
        lock (Pooled)
        {
            Pooled.Add(connectionString);
        }

        return connectionString;
    }

    /// <summary>Creates an empty database and returns its connection string.</summary>
    /// <param name="name">A lower-case identifier: PostgreSQL takes no parameter for a name, so it is checked here.</param>
    public async Task<string> CreateDatabaseAsync(string name)
    {
        if (!DatabaseName().IsMatch(name))
        {
            throw new ArgumentException($"\"{name}\" is not a lower-case identifier.", nameof(name));
        }

        await using var connection = new NpgsqlConnection(ConnectionString());
        await connection.OpenAsync(AcceptanceRun.Ct);
        await using var command = new NpgsqlCommand($"CREATE DATABASE {name} TEMPLATE template0", connection);
        await command.ExecuteNonQueryAsync(AcceptanceRun.Ct);
        return ConnectionString(name);
    }

    /// <summary>
    /// Sets the database server's clock to the machine's plus <paramref name="offset"/>, to the second, and waits until
    /// the server reads it.
    /// </summary>
    public async Task SetClockOffsetAsync(TimeSpan offset)
    {
        var seconds = (long)Math.Round(offset.TotalSeconds);
        var text = seconds >= 0 ? "+" + seconds.ToString(CultureInfo.InvariantCulture) : seconds.ToString(CultureInfo.InvariantCulture);
        await DockerAsync("exec", Container, "sh", "-c", $"echo \"$1\" > {_offsetFile}", "sh", text);

        var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(30);
        while (true)
        {
            var difference = await NowAsync() - DateTimeOffset.UtcNow;
            if ((difference - TimeSpan.FromSeconds(seconds)).Duration() < TimeSpan.FromSeconds(2))
            {
                return;
            }

            if (DateTimeOffset.UtcNow > deadline)
            {
                throw new InvalidOperationException($"The database clock is {difference} from the machine's, not the {text} s set.");
            }

            await Task.Delay(100, AcceptanceRun.Ct);
        }
    }

    /// <summary>The database server's clock, as clock_timestamp() reads it.</summary>
    public async Task<DateTimeOffset> NowAsync()
    {
        await using var connection = new NpgsqlConnection(ConnectionString());
        await connection.OpenAsync(AcceptanceRun.Ct);
        await using var command = new NpgsqlCommand("SELECT clock_timestamp()", connection);
        return new DateTimeOffset((DateTime)(await command.ExecuteScalarAsync(AcceptanceRun.Ct))!, TimeSpan.Zero);
    }

    /// <summary>Stops the container: the store is down until <see cref="StartAgainAsync"/>.</summary>
    public async Task StopAsync()
    {
        await DockerAsync("stop", "-t", "5", Container);

        // The pooled connections died with the server; a read after the restart would take one.
        ClearPools();
    }

    /// <summary>Starts the stopped container again, with its data and on its port, and waits until it accepts connections.</summary>
    public async Task StartAgainAsync()
    {
        await DockerAsync("start", Container);
        await WaitUntilReadyAsync();
    }

    /// <summary>Removes the container and its volume, whatever the test's token says.</summary>
    public async ValueTask DisposeAsync()
    {
        ClearPools();
        try
        {
            await CommandLine.RunAsync("docker", ["rm", "--force", "--volumes", Container], timeout: TimeSpan.FromMinutes(2), ct: CancellationToken.None);
        }
        catch (InvalidOperationException)
        {
            // Never created; nothing to remove.
        }
    }

    private static async Task BuildImageAsync()
    {
        await _imageBuild.WaitAsync(AcceptanceRun.Ct);
        try
        {
            if (!_imageBuilt)
            {
                await CommandLine.RunAsync(
                    "docker",
                    ["build", "--quiet", "--tag", _image, "--build-arg", $"POSTGRES_IMAGE={BaseImage}", Path.Combine(DemoApps.AppsSource, "Postgres")],
                    timeout: TimeSpan.FromMinutes(10));
                _imageBuilt = true;
            }
        }
        finally
        {
            _imageBuild.Release();
        }
    }

    /// <summary>A loopback port free now, for a container published on a port that stays its own across a restart.</summary>
    internal static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static Task<string> DockerAsync(params string[] arguments) => DockerAsync(null, arguments);

    private static Task<string> DockerAsync(IReadOnlyDictionary<string, string>? environment, params string[] arguments) =>
        CommandLine.RunAsync("docker", arguments, environment: environment, timeout: TimeSpan.FromMinutes(2));

    private void ClearPools()
    {
        string[] pooled;
        lock (Pooled)
        {
            pooled = [.. Pooled];
        }

        foreach (var connectionString in pooled)
        {
            using var connection = new NpgsqlConnection(connectionString);
            NpgsqlConnection.ClearPool(connection);
        }
    }

    // The image restarts the server once it has initialised the data directory, so a first connection can still fail.
    private async Task WaitUntilReadyAsync()
    {
        Exception? last = null;
        for (var attempt = 0; attempt < 240; attempt++)
        {
            try
            {
                await NowAsync();
                return;
            }
            catch (Exception exception) when (exception is NpgsqlException or IOException or TimeoutException)
            {
                last = exception;
                await Task.Delay(250, AcceptanceRun.Ct);
            }
        }

        var logs = await CommandLine.RunAsync("docker", ["logs", "--tail", "40", Container], timeout: TimeSpan.FromMinutes(1));
        throw new InvalidOperationException($"The PostgreSQL container {Container} did not accept connections in time. Its last log lines:\n{logs}", last);
    }

    // The tests compare the database's times with the machine's; a container clock that drifted (Docker Desktop's VM can
    // after the host sleeps) would fail them with misleading messages, so it fails here, saying so.
    private async Task RequireMachineClockAsync()
    {
        var drift = await NowAsync() - DateTimeOffset.UtcNow;
        if (drift.Duration() > TimeSpan.FromSeconds(1))
        {
            throw new InvalidOperationException(
                $"The container's clock is {drift} from this machine's before any offset is set. Restart Docker's VM, or sync its clock, and run again.");
        }
    }

    [GeneratedRegex("^[a-z_][a-z0-9_]{0,62}$")]
    private static partial Regex DatabaseName();
}
