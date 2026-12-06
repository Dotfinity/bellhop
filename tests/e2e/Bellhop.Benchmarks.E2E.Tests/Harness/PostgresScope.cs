using System.Security.Cryptography;
using Npgsql;

namespace Bellhop.Benchmarks.Tests.Harness;

/// <summary>
/// A schema of its own for one measure on the benchmark's PostgreSQL server, which the node creates by AutoMigrate and
/// the scope drops when disposed, so measures never share tables or leave them behind.
/// </summary>
public sealed class PostgresScope : IAsyncDisposable
{
    private static readonly TimeSpan _serverWait = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan _retryStep = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan _cleanupWait = TimeSpan.FromSeconds(30);

    private readonly NpgsqlDataSource _dataSource;

    private PostgresScope(NpgsqlDataSource dataSource, string connectionString, string schema, string version)
    {
        _dataSource = dataSource;
        ConnectionString = connectionString;
        Schema = schema;
        Version = version;
    }

    public string ConnectionString { get; }

    /// <summary>The measure's schema: bench_, the measure's short name, and 8 random hex digits.</summary>
    public string Schema { get; }

    /// <summary>The server's version, as <c>SHOW server_version</c> reports it.</summary>
    public string Version { get; }

    /// <summary>
    /// Waits up to 60 s for the server to accept a connection, as a container may still be starting, and reads its
    /// version; an error that is not transient, such as a wrong password, fails at once.
    /// </summary>
    /// <param name="shortName">Lowercase letters naming the measure in its schema's name.</param>
    public static async Task<PostgresScope> OpenAsync(string connectionString, string shortName, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(shortName);
        if (!shortName.All(char.IsAsciiLetterLower))
        {
            throw new ArgumentException("A measure's short name is lowercase letters a-z.", nameof(shortName));
        }

        NpgsqlDataSource dataSource;
        try
        {
            dataSource = NpgsqlDataSource.Create(connectionString);
        }
        catch (ArgumentException)
        {
            // Npgsql's message can quote the string's values, the password among them.
#pragma warning disable MA0054 // The caught exception's message would show the connection string, password included.
            throw new InvalidOperationException($"{BenchmarkSettings.PostgresVariable} is not a valid Npgsql connection string.");
#pragma warning restore MA0054
        }

        try
        {
            var version = await ReadVersionAsync(dataSource, ct);
            var schema = $"bench_{shortName}_{RandomNumberGenerator.GetHexString(8, lowercase: true)}";
            return new PostgresScope(dataSource, connectionString, schema, version);
        }
        catch
        {
            await dataSource.DisposeAsync();
            throw;
        }
    }

    public ServerInfo Server(BenchmarkSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return new ServerInfo(
            "PostgreSQL", Version, settings.Describe("BELLHOP_BENCH_POSTGRES_IMAGE"), settings.Describe("BELLHOP_BENCH_SERVER_LOCATION"));
    }

    public async ValueTask DisposeAsync()
    {
        // Bounded, and apart from the test's token, so a cancelled or failed measure still drops its schema.
        using var cleanup = new CancellationTokenSource(_cleanupWait, BenchmarkRun.Time);
        try
        {
            await using var command = _dataSource.CreateCommand($"DROP SCHEMA IF EXISTS \"{Schema}\" CASCADE");
            await command.ExecuteNonQueryAsync(cleanup.Token);
        }
        catch (Exception exception)
        {
            // A schema left behind costs a manual drop; throwing would hide the measure's own result or failure.
            BenchmarkRun.ReportCleanupFailure($"Schema {Schema} was not dropped", exception);
        }
        finally
        {
            await _dataSource.DisposeAsync();
        }
    }

    private static async Task<string> ReadVersionAsync(NpgsqlDataSource dataSource, CancellationToken ct)
    {
        var time = BenchmarkRun.Time;
        var waitStarted = time.GetTimestamp();
        while (true)
        {
            try
            {
                await using var command = dataSource.CreateCommand("SHOW server_version");
                return (string?)await command.ExecuteScalarAsync(ct) ?? "unknown";
            }
            catch (NpgsqlException exception) when (exception.IsTransient && time.GetElapsedTime(waitStarted) < _serverWait)
            {
                await Task.Delay(_retryStep, time, ct);
            }
            catch (NpgsqlException exception) when (exception.IsTransient)
            {
                throw new InvalidOperationException(
                    $"The PostgreSQL server of {BenchmarkSettings.PostgresVariable} accepted no connection within {_serverWait.TotalSeconds:0} s.", exception);
            }
            catch (NpgsqlException exception)
            {
                // Such as a wrong password (28P01) or a missing database: waiting does not fix it. Npgsql's message
                // names the error and the user, never the connection string.
                throw new InvalidOperationException(
                    $"The PostgreSQL server of {BenchmarkSettings.PostgresVariable} refused the connection with an error a retry does not fix.", exception);
            }
        }
    }
}
