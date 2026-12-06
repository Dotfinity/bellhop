using System.Diagnostics;
using System.Globalization;
using Bellhop.PostgreSql.Tests.TestSupport;
using Npgsql;

[assembly: AssemblyFixture(typeof(PostgresServer))]

namespace Bellhop.PostgreSql.Tests.TestSupport;

/// <summary>
/// The PostgreSQL server the suite runs against: the one <see cref="ConnectionVariable"/> names, or else a throwaway
/// container of <see cref="ImageVariable"/> (<see cref="DefaultImage"/> when unset) that Docker starts for the run and
/// removes after it. CI runs the suite once per supported major version by setting the image.
/// </summary>
/// <remarks>
/// The container's password is the suite's canary secret, so the secret scan catches a log or start failure that
/// leaks the connection string. Each test gets a database of its own (<see cref="CreateDatabaseAsync"/>).
/// </remarks>
public sealed class PostgresServer : IAsyncLifetime
{
    public const string ConnectionVariable = "BELLHOP_POSTGRES";
    public const string ImageVariable = "BELLHOP_POSTGRES_IMAGE";
    public const string DefaultImage = "postgres:18-alpine";

    // Not "bellhop": the default search path starts with the user's name, which would hide SQL that leaves out the schema.
    private const string _user = "tester";

    private string? _container;
    private NpgsqlDataSource? _admin;
    private bool _tracksStatements;

    /// <summary>The connection string of the server's maintenance database, with a user that may create databases.</summary>
    public string ConnectionString { get; private set; } = "";

    /// <summary>The server's major version, as <c>server_version_num</c> gives it divided by 10000.</summary>
    public int MajorVersion { get; private set; }

    public async ValueTask InitializeAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        if (Environment.GetEnvironmentVariable(ConnectionVariable) is { Length: > 0 } given)
        {
            ConnectionString = given;
        }
        else
        {
            ConnectionString = await StartContainerAsync(ct);
        }

        _admin = NpgsqlDataSource.Create(ConnectionString);
        await WaitUntilReadyAsync(ct);
        await using var command = _admin.CreateCommand("SELECT current_setting('server_version_num')::int / 10000");
        MajorVersion = (int)(await command.ExecuteScalarAsync(ct))!;
        _tracksStatements = await TrackStatementsAsync(ct);
    }

    /// <summary>Creates an empty database for one test; disposing it drops the database.</summary>
    public async Task<TestDatabase> CreateDatabaseAsync()
    {
        var name = $"bellhop_test_{Guid.NewGuid():N}";
        await using (var command = _admin!.CreateCommand($"CREATE DATABASE {name} TEMPLATE template0"))
        {
            await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        }

        var connectionString = new NpgsqlConnectionStringBuilder(ConnectionString) { Database = name }.ConnectionString;
        return new TestDatabase(name, connectionString, _admin, _tracksStatements);
    }

    public async ValueTask DisposeAsync()
    {
        if (_admin is not null)
        {
            await _admin.DisposeAsync();
        }

        if (_container is not null)
        {
            await DockerAsync(CancellationToken.None, "rm", "--force", "--volumes", _container);
        }
    }

    private async Task<string> StartContainerAsync(CancellationToken ct)
    {
        var image = Environment.GetEnvironmentVariable(ImageVariable) is { Length: > 0 } configured ? configured : DefaultImage;
        string started;
        try
        {
            started = await DockerAsync(
                ct,
                "run", "--detach", "--rm",
                "--label", "bellhop-tests=postgres",
                "--publish", "127.0.0.1::5432",
                "--env", $"POSTGRES_USER={_user}",
                "--env", $"POSTGRES_PASSWORD={SecretScan.CanaryPassword}",
                "--tmpfs", "/var/lib/postgresql",
                image,
                "-c", "max_connections=500",
                "-c", "fsync=off",
                // The measurements count each node's statements at the server. The suite runs far more distinct
                // statements than the default 5,000 entries hold, and a full table evicts the least used.
                "-c", "shared_preload_libraries=pg_stat_statements",
                "-c", "pg_stat_statements.track=all",
                "-c", "pg_stat_statements.max=50000");
        }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            throw new InvalidOperationException(
                $"The PostgreSQL tests need a server: set {ConnectionVariable} to a connection string of a user that may create " +
                $"databases, or start Docker so the tests can run {image}. {exception.Message}",
                exception);
        }

        _container = started.Trim();
        var port = (await DockerAsync(ct, "port", _container, "5432/tcp")).Split('\n')[0].Trim();
        return new NpgsqlConnectionStringBuilder
        {
            Host = "127.0.0.1",
            Port = int.Parse(port[(port.LastIndexOf(':') + 1)..], CultureInfo.InvariantCulture),
            Database = "postgres",
            Username = _user,
            Password = SecretScan.CanaryPassword,
        }.ConnectionString;
    }

    // pg_stat_statements keeps a dropped database's entries until it evicts them, and a full run's databases leave far
    // more than it holds, so the evictions would fail every count. A test's database forgets its entries as it is
    // dropped, which needs the extension where it is dropped from.
    private async Task<bool> TrackStatementsAsync(CancellationToken ct)
    {
        await using (var loaded = _admin!.CreateCommand("SELECT current_setting('shared_preload_libraries') LIKE '%pg_stat_statements%'"))
        {
            if (!(bool)(await loaded.ExecuteScalarAsync(ct))!)
            {
                return false;
            }
        }

        await using var create = _admin.CreateCommand("CREATE EXTENSION IF NOT EXISTS pg_stat_statements");
        await create.ExecuteNonQueryAsync(ct);
        return true;
    }

    // The image restarts the server once it has initialised the data directory, so a first connection can still fail.
    private async Task WaitUntilReadyAsync(CancellationToken ct)
    {
        Exception? last = null;
        for (var attempt = 0; attempt < 240; attempt++)
        {
            try
            {
                await using var connection = await _admin!.OpenConnectionAsync(ct);
                await using var command = new NpgsqlCommand("SELECT 1", connection);
                await command.ExecuteScalarAsync(ct);
                return;
            }
            catch (Exception exception) when (exception is NpgsqlException or IOException or TimeoutException)
            {
                last = exception;
                await Task.Delay(250, ct);
            }
        }

        throw new InvalidOperationException("The PostgreSQL server for the tests did not accept connections within a minute.", last);
    }

    private static async Task<string> DockerAsync(CancellationToken ct, params string[] arguments)
    {
        var start = new ProcessStartInfo("docker")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync(ct);
        var error = process.StandardError.ReadToEndAsync(ct);
        await process.WaitForExitAsync(ct);
        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException($"docker {arguments[0]} exited with {process.ExitCode}: {(await error).Trim()}");
        }

        return await output;
    }
}
