using System.Diagnostics;
using System.Globalization;
using Bellhop.SqlServer.Tests.TestSupport;
using Microsoft.Data.SqlClient;

[assembly: AssemblyFixture(typeof(SqlServerServer))]

namespace Bellhop.SqlServer.Tests.TestSupport;

/// <summary>
/// The SQL Server the suite runs against: the one <see cref="ConnectionVariable"/> names, or else a throwaway container
/// of <see cref="ImageVariable"/> (<see cref="DefaultImage"/> when unset) that Docker starts for the run and removes
/// after it. CI runs the suite once per supported major version by setting the image.
/// </summary>
/// <remarks>
/// The container's SA password is the suite's canary secret, so the secret scan catches a log or start failure that
/// leaks the connection string. SA's default schema is dbo, so SQL that leaves out Bellhop's schema finds no table. Each
/// test gets a database of its own (<see cref="CreateDatabaseAsync"/>).
/// </remarks>
public sealed class SqlServerServer : IAsyncLifetime
{
    public const string ConnectionVariable = "BELLHOP_SQLSERVER";
    public const string ImageVariable = "BELLHOP_SQLSERVER_IMAGE";
    public const string DefaultImage = "mcr.microsoft.com/mssql/server:2025-latest";

    // The server starts in a few seconds on a warm machine, but recovering its system databases can take half a minute
    // on a busy one.
    private static readonly TimeSpan StartTimeout = TimeSpan.FromMinutes(2);

    private string? _container;

    /// <summary>The connection string of a login that may create databases, on the server's master database.</summary>
    public string ConnectionString { get; private set; } = "";

    /// <summary>The server's major version, as <c>SERVERPROPERTY('ProductMajorVersion')</c> gives it: 17 for SQL Server 2025.</summary>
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

        await WaitUntilReadyAsync(ct);
        await using var connection = new SqlConnection(ConnectionString);
        await connection.OpenAsync(ct);
        await using var command = new SqlCommand("SELECT CAST(SERVERPROPERTY('ProductMajorVersion') AS int)", connection);
        MajorVersion = (int)(await command.ExecuteScalarAsync(ct))!;
    }

    /// <summary>Creates an empty database for one test; disposing it drops the database.</summary>
    /// <param name="readCommittedSnapshot">
    /// Turns READ_COMMITTED_SNAPSHOT on, as Azure SQL Database has it; otherwise it keeps the server's default, off.
    /// </param>
    public async Task<TestDatabase> CreateDatabaseAsync(bool readCommittedSnapshot = false)
    {
        var name = $"bellhop_test_{Guid.NewGuid():N}";
        // Commits return before the log is flushed, as PostgreSQL's server runs with fsync off: no test survives the
        // server, and the run writes far less.
        var sql = $"CREATE DATABASE [{name}]; ALTER DATABASE [{name}] SET DELAYED_DURABILITY = FORCED;";
        if (readCommittedSnapshot)
        {
            sql += $" ALTER DATABASE [{name}] SET READ_COMMITTED_SNAPSHOT ON WITH ROLLBACK IMMEDIATE;";
        }

        await using (var connection = new SqlConnection(ConnectionString))
        {
            await connection.OpenAsync(TestContext.Current.CancellationToken);
            await using var command = new SqlCommand(sql, connection);
            await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        }

        var connectionString = new SqlConnectionStringBuilder(ConnectionString) { InitialCatalog = name }.ConnectionString;
        return new TestDatabase(name, connectionString, ConnectionString);
    }

    public async ValueTask DisposeAsync()
    {
        SqlConnection.ClearAllPools();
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
                "--label", "bellhop-tests=sqlserver",
                "--publish", "127.0.0.1::1433",
                "--env", "ACCEPT_EULA=Y",
                "--env", $"MSSQL_SA_PASSWORD={SecretScan.CanaryPassword}",
                // The server takes 80% of the machine's memory for its buffer pool by default; the suite's databases are
                // small, and the rest of the machine needs it.
                "--env", "MSSQL_MEMORY_LIMIT_MB=2048",
                image);
        }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            throw new InvalidOperationException(
                $"The SQL Server tests need a server: set {ConnectionVariable} to a connection string of a login that may create " +
                $"databases, or start Docker so the tests can run {image} (set {ImageVariable} for another image). {exception.Message}",
                exception);
        }

        _container = started.Trim();
        var port = (await DockerAsync(ct, "port", _container, "1433/tcp")).Split('\n')[0].Trim();
        return new SqlConnectionStringBuilder
        {
            DataSource = string.Create(CultureInfo.InvariantCulture, $"127.0.0.1,{int.Parse(port[(port.LastIndexOf(':') + 1)..], CultureInfo.InvariantCulture)}"),
            InitialCatalog = "master",
            UserID = "sa",
            Password = SecretScan.CanaryPassword,
            // The container's certificate is self-signed: the connection is still encrypted, but nothing can vouch for it.
            Encrypt = SqlConnectionEncryptOption.Mandatory,
            TrustServerCertificate = true,
        }.ConnectionString;
    }

    // A pooled connection that failed would make the next opens fail at once for a while (SqlClient's pool blocking
    // period), so each attempt opens a connection of its own.
    private async Task WaitUntilReadyAsync(CancellationToken ct)
    {
        var probe = new SqlConnectionStringBuilder(ConnectionString) { Pooling = false, ConnectTimeout = 5 }.ConnectionString;
        var waited = Stopwatch.StartNew();
        Exception? last = null;
        for (var attempt = 1; waited.Elapsed < StartTimeout; attempt++)
        {
            try
            {
                await using var connection = new SqlConnection(probe);
                await connection.OpenAsync(ct);
                await using var command = new SqlCommand("SELECT 1", connection);
                await command.ExecuteScalarAsync(ct);
                return;
            }
            catch (SqlException exception)
            {
                last = exception;
            }

            // The container is removed when the server exits, as it does when the image refuses the SA password.
            if (_container is not null && attempt % 10 == 0 && !await IsRunningAsync(ct))
            {
                throw new InvalidOperationException("The SQL Server container for the tests stopped while it was starting.", last);
            }

            await Task.Delay(500, ct);
        }

        throw new InvalidOperationException(
            $"The SQL Server for the tests did not accept logins within {StartTimeout.TotalMinutes:0} minutes.", last);
    }

    private async Task<bool> IsRunningAsync(CancellationToken ct)
    {
        try
        {
            return (await DockerAsync(ct, "inspect", "--format", "{{.State.Running}}", _container!)).Trim() == "true";
        }
        catch (InvalidOperationException)
        {
            return false;
        }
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
