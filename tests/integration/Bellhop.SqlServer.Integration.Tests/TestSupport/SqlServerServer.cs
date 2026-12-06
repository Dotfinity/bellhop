using System.Diagnostics;
using System.Globalization;
using System.Text;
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

    // The server starts in a few seconds on a warm machine, but recovering its system databases can take much longer on
    // one busy with the rest of the gate.
    private static readonly TimeSpan _startTimeout = TimeSpan.FromMinutes(3);

    // The first line sqlservr writes to stderr as it dies, and the first the image's crash handler writes to stdout.
    private const string _crashReportStart = "This program has encountered a fatal error";
    private const string _crashHandlerStart = "Executing: /opt/mssql/bin/handle-crash.sh";

    private string? _container;

    /// <summary>The connection string of a login that may create databases, on the server's master database.</summary>
    public string ConnectionString { get; private set; } = "";

    /// <summary>The server's major version, as <c>SERVERPROPERTY('ProductMajorVersion')</c> gives it: 17 for SQL Server 2025.</summary>
    public int MajorVersion { get; private set; }

    public async ValueTask InitializeAsync()
    {
        var ct = TestContext.Current.CancellationToken;
        var waited = Stopwatch.StartNew();
        try
        {
            if (Environment.GetEnvironmentVariable(ConnectionVariable) is { Length: > 0 } given)
            {
                ConnectionString = given;
                await WaitUntilReadyAsync(waited, ct);
            }
            else
            {
                await StartContainerAsync(waited, ct);
            }

            await using var connection = new SqlConnection(ConnectionString);
            await connection.OpenAsync(ct);
            await using var command = new SqlCommand("SELECT CAST(SERVERPROPERTY('ProductMajorVersion') AS int)", connection);
            MajorVersion = (int)(await command.ExecuteScalarAsync(ct))!;
        }
        catch
        {
            // Without --rm a container that failed would stay behind, whether or not xUnit disposes a fixture that
            // failed to start.
            if (_container is not null)
            {
                await RemoveContainerAsync();
            }

            throw;
        }
    }

    /// <summary>Creates an empty database for one test; disposing it drops the database.</summary>
    /// <param name="readCommittedSnapshot">
    /// Turns READ_COMMITTED_SNAPSHOT on, as Azure SQL Database has it; otherwise it keeps the server's default, off.
    /// </param>
    /// <param name="durable">
    /// Keeps full durability, as a production database has it: each commit waits for its log to be flushed, so a
    /// transaction holds its locks as long as it would there, and writes that race overlap as they would.
    /// </param>
    public async Task<TestDatabase> CreateDatabaseAsync(bool readCommittedSnapshot = false, bool durable = false)
    {
        var name = $"bellhop_test_{Guid.NewGuid():N}";
        // Commits return before the log is flushed, as PostgreSQL's server runs with fsync off: no test survives the
        // server, and the run writes far less. It also shortens every transaction, so a race between writes can pass
        // here that deadlocks on a production server: a test of such a race asks for a durable database.
        var sql = durable
            ? $"CREATE DATABASE [{name}];"
            : $"CREATE DATABASE [{name}]; ALTER DATABASE [{name}] SET DELAYED_DURABILITY = FORCED;";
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
            await RemoveContainerAsync();
        }
    }

    // A container that stops is not replaced: the run fails with why it stopped, so the cause is found rather than hidden.
    private async Task StartContainerAsync(Stopwatch waited, CancellationToken ct)
    {
        ConnectionString = await RunContainerAsync(ct);
        if (await WaitUntilReadyAsync(waited, ct) is { } stopped)
        {
            throw new InvalidOperationException($"The SQL Server container for the tests stopped while it was starting. {stopped}");
        }
    }

    private async Task<string> RunContainerAsync(CancellationToken ct)
    {
        var image = Environment.GetEnvironmentVariable(ImageVariable) is { Length: > 0 } configured ? configured : DefaultImage;
        string started;
        try
        {
            started = await DockerAsync(
                ct,
                // No --rm: a container that stops keeps its state and logs for the failure, and the fixture removes it.
                "run", "--detach",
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
    // period), so each attempt opens a connection of its own. Its timeout is SqlClient's default: on a loaded machine
    // Docker's port proxy and the TLS handshake alone can take seconds, and a shorter one gives up on a server that answers.
    // Returns null once the server accepts logins, or why its container stopped.
    private async Task<string?> WaitUntilReadyAsync(Stopwatch waited, CancellationToken ct)
    {
        var probe = new SqlConnectionStringBuilder(ConnectionString) { Pooling = false, ConnectTimeout = 15 }.ConnectionString;
        Exception? last = null;
        string? inspectFailure = null;
        while (waited.Elapsed < _startTimeout)
        {
            try
            {
                await using var connection = new SqlConnection(probe);
                await connection.OpenAsync(ct);
                await using var command = new SqlCommand("SELECT 1", connection);
                await command.ExecuteScalarAsync(ct);
                return null;
            }
            catch (SqlException exception)
            {
                last = exception;
            }

            if (_container is not null)
            {
                try
                {
                    if (await StoppedAsync(ct) is { } stopped)
                    {
                        return stopped;
                    }

                    inspectFailure = null;
                }
                // On a loaded machine docker itself can fail, which says nothing about the container: keep waiting.
                catch (InvalidOperationException exception)
                {
                    inspectFailure = exception.Message;
                }
            }

            await Task.Delay(500, ct);
        }

        throw new InvalidOperationException(
            $"The SQL Server for the tests did not accept logins within {_startTimeout.TotalMinutes:0} minutes." +
            (inspectFailure is null ? "" : $" The last look at its container failed: {inspectFailure}"),
            last);
    }

    // Null while the container runs; otherwise its state, its output and its error log, which never hold the SA password.
    private async Task<string?> StoppedAsync(CancellationToken ct)
    {
        var state = (await DockerAsync(
            ct, "inspect", "--format", "{{.State.Status}} {{.State.ExitCode}} {{.State.OOMKilled}} {{.State.Error}}", _container!)).Trim();
        if (state.StartsWith("running ", StringComparison.Ordinal))
        {
            return null;
        }

        // sqlservr writes its crash report to stderr, and the image's crash handler then writes hundreds of lines to both
        // streams: the server's last lines are those on stdout before the handler starts, and the report is read from its start.
        var (output, errors) = await DockerOutputsAsync(ct, "logs", "--tail", "3000", _container!);
        var handler = output.FindIndex(line => line.StartsWith(_crashHandlerStart, StringComparison.Ordinal));
        var crash = errors.FindIndex(line => line.StartsWith(_crashReportStart, StringComparison.Ordinal));
        var report = new StringBuilder()
            .Append(CultureInfo.InvariantCulture, $"Its state (status, exit code, OOM-killed, error): {state}.").AppendLine()
            .AppendLine(handler < 0 ? "Its last log lines:" : "Its last log lines before its crash handler ran:")
            .AppendLine(Tail(handler < 0 ? output : output[..handler], 30));
        if (crash >= 0)
        {
            report.AppendLine("Its crash report:").AppendLine(CrashReport(errors.Skip(crash)));
        }
        else if (errors.Count > 0)
        {
            report.AppendLine("Its last error output lines:").AppendLine(Tail(errors, 20));
        }

        return report.AppendLine("The end of its error log:").Append(await ErrorLogTailAsync(ct)).ToString();
    }

    // The report sqlservr writes as it dies, up to its timestamp: the reason, the signal, the stack and the process.
    private static string CrashReport(IEnumerable<string> lines)
    {
        var report = new List<string>();
        foreach (var line in lines.Take(80))
        {
            report.Add(line);
            if (line.TrimStart().StartsWith("Timestamp:", StringComparison.Ordinal))
            {
                break;
            }
        }

        return string.Join(Environment.NewLine, report);
    }

    // Why sqlservr stopped during setup is in its own error log, which docker cp reads from a stopped container too. It is
    // copied to a file rather than read as the tar stream docker cp writes to stdout: after a crash that stream once ended
    // early with nothing to say why, while a copy to a file fails with docker's own error.
    // SQL Server on Linux writes the log in UTF-8; a byte order mark, as Windows servers write, is still honoured.
    private async Task<string> ErrorLogTailAsync(CancellationToken ct)
    {
        var copies = Directory.CreateTempSubdirectory("bellhop-sqlserver-");
        try
        {
            var copy = Path.Combine(copies.FullName, "errorlog");
            await DockerAsync(ct, "cp", $"{_container}:/var/opt/mssql/log/errorlog", copy);
            return Tail((await File.ReadAllTextAsync(copy, Encoding.UTF8, ct)).Split('\n'), 60);
        }
        catch (Exception exception) when (exception is InvalidOperationException or IOException)
        {
            return $"(it could not be read: {exception.Message})";
        }
        finally
        {
            copies.Delete(recursive: true);
        }
    }

    private static string Tail(IEnumerable<string> lines, int count) =>
        string.Join(Environment.NewLine, lines.Select(line => line.TrimEnd('\r')).Where(line => line.Length > 0).TakeLast(count));

    private async Task RemoveContainerAsync()
    {
        var container = _container!;
        _container = null;
        await DockerAsync(CancellationToken.None, "rm", "--force", "--volumes", container);
    }

    private static async Task<string> DockerAsync(CancellationToken ct, params string[] arguments) =>
        (await RunDockerAsync(arguments, ct)).Output;

    // For docker logs, which passes the container's stderr on as its own.
    private static async Task<(List<string> Output, List<string> Errors)> DockerOutputsAsync(CancellationToken ct, params string[] arguments)
    {
        var (output, errors) = await RunDockerAsync(arguments, ct);
        return (Lines(output), Lines(errors));

        // The crash handler starts its first line with a carriage return.
        static List<string> Lines(string text) => [.. text.Split('\n').Select(line => line.Trim('\r'))];
    }

    private static async Task<(string Output, string Errors)> RunDockerAsync(string[] arguments, CancellationToken ct)
    {
        using var process = StartDocker(arguments);
        var output = process.StandardOutput.ReadToEndAsync(ct);
        var error = process.StandardError.ReadToEndAsync(ct);
        await process.WaitForExitAsync(ct);
        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException($"docker {arguments[0]} exited with {process.ExitCode}: {(await error).Trim()}");
        }

        return (await output, await error);
    }

    private static Process StartDocker(params string[] arguments)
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

        return Process.Start(start)!;
    }
}
