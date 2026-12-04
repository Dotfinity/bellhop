using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using Microsoft.Data.SqlClient;

namespace Bellhop.Acceptance.Tests.TestSupport;

/// <summary>
/// The store an upgrade test's or an M2 test's nodes share, empty at the start: PostgreSQL, SQL Server or Redis in a
/// Docker container of the test's own, a SQLite file in its records folder, or the in-memory store, which has no server.
/// Disposing it removes the container, also when the test was cancelled.
/// </summary>
/// <remarks>
/// The containers take the images the stores' own tests take, with the same variables to change them. Their passwords
/// are random for each container; the test checks that no node ever writes one.
/// </remarks>
internal sealed class UpgradeStore : IAsyncDisposable
{
    public const string RedisImageVariable = "BELLHOP_REDIS_IMAGE";
    public const string RedisDefaultImage = "redis:7.2.17-alpine";
    public const string SqlServerImageVariable = "BELLHOP_SQLSERVER_IMAGE";
    public const string SqlServerDefaultImage = "mcr.microsoft.com/mssql/server:2025-latest";

    private const string Label = "bellhop-tests=acceptance";
    private const string Database = "upgrade";

    // As the SQL Server tests wait: recovering its system databases can take minutes on a busy machine.
    private static readonly TimeSpan SqlServerStartTimeout = TimeSpan.FromMinutes(3);
    private static readonly TimeSpan RedisStartTimeout = TimeSpan.FromSeconds(60);

    private readonly Func<ValueTask> _remove;

    private UpgradeStore(string kind, string connectionString, string? password, string description, Func<ValueTask> remove)
    {
        Kind = kind;
        ConnectionString = connectionString;
        Password = password;
        Description = description;
        _remove = remove;
    }

    /// <summary>The app's Upgrade:Store or M2:Store value for this store.</summary>
    public string Kind { get; }

    public string ConnectionString { get; }

    /// <summary>The password in <see cref="ConnectionString"/>; null for SQLite and the in-memory store.</summary>
    public string? Password { get; }

    /// <summary>The server's image, or the database file, for the test's record.</summary>
    public string Description { get; }

    /// <summary>A PostgreSQL server as the acceptance run starts one, with an empty database.</summary>
    public static async Task<UpgradeStore> StartPostgresAsync()
    {
        var postgres = await ClockedPostgres.StartAsync();
        try
        {
            var connectionString = await postgres.CreateDatabaseAsync(Database);
            return new UpgradeStore("Postgres", connectionString, postgres.Password, ClockedPostgres.BaseImage, postgres.DisposeAsync);
        }
        catch
        {
            await postgres.DisposeAsync();
            throw;
        }
    }

    /// <summary>The in-memory store: no server and no connection string, as the one node keeps its jobs in its process.</summary>
    public static UpgradeStore InMemory() => new("InMemory", "", null, "in the node's process", () => ValueTask.CompletedTask);

    /// <summary>A new SQLite database file in <paramref name="records"/>, so it stays for the test's record.</summary>
    public static Task<UpgradeStore> StartSqliteAsync(string records)
    {
        var file = Path.Combine(records, Database + ".db");
        var connectionString = new DbConnectionStringBuilder { ["Data Source"] = file }.ConnectionString;
        return Task.FromResult(new UpgradeStore("Sqlite", connectionString, null, file, () => ValueTask.CompletedTask));
    }

    /// <summary>A Redis server in a container, keeping nothing on disk, with a password.</summary>
    public static async Task<UpgradeStore> StartRedisAsync()
    {
        var image = Image(RedisImageVariable, RedisDefaultImage);
        var password = "upgrade-pw-" + RandomNumberGenerator.GetHexString(16, lowercase: true);
        var container = NewContainerName();
        var secret = new Dictionary<string, string> { ["REDIS_PASSWORD"] = password };
        try
        {
            // The password is named only, so docker reads it from its own environment and no command line holds it.
            await DockerAsync(
                secret,
                "run", "--detach", "--name", container, "--label", Label, "--publish", "127.0.0.1::6379", "--env", "REDIS_PASSWORD",
                image, "sh", "-c", """exec redis-server --save "" --appendonly no --requirepass "$REDIS_PASSWORD" """);
            var port = await PortAsync(container, 6379);
            var waited = Stopwatch.StartNew();
            while (!await RedisAnswersAsync(container))
            {
                if (waited.Elapsed > RedisStartTimeout)
                {
                    throw new TimeoutException($"The Redis container {container} ({image}) did not answer PING within {RedisStartTimeout}.");
                }

                await Task.Delay(250, AcceptanceRun.Ct);
            }

            return new UpgradeStore("Redis", $"127.0.0.1:{port},password={password}", password, image, () => RemoveAsync(container));
        }
        catch
        {
            await RemoveAsync(container);
            throw;
        }
    }

    /// <summary>A SQL Server in a container, as the SQL Server tests start one, with an empty database.</summary>
    public static async Task<UpgradeStore> StartSqlServerAsync()
    {
        var image = Image(SqlServerImageVariable, SqlServerDefaultImage);
        // Upper and lower case, a digit and a symbol, as SQL Server's password policy wants.
        var password = "Upgrade-" + RandomNumberGenerator.GetHexString(16, lowercase: true) + "-Aa1";
        var container = NewContainerName();
        try
        {
            await DockerAsync(
                new Dictionary<string, string> { ["MSSQL_SA_PASSWORD"] = password },
                "run", "--detach", "--name", container, "--label", Label, "--publish", "127.0.0.1::1433",
                "--env", "ACCEPT_EULA=Y", "--env", "MSSQL_SA_PASSWORD",
                // The server takes 80% of the machine's memory for its buffer pool by default.
                "--env", "MSSQL_MEMORY_LIMIT_MB=2048",
                image);
            var port = await PortAsync(container, 1433);
            var master = new SqlConnectionStringBuilder
            {
                DataSource = string.Create(CultureInfo.InvariantCulture, $"127.0.0.1,{port}"),
                InitialCatalog = "master",
                UserID = "sa",
                Password = password,
                // The container's certificate is self-signed: the connection is still encrypted, but nothing vouches for it.
                Encrypt = SqlConnectionEncryptOption.Mandatory,
                TrustServerCertificate = true,
            };
            await CreateSqlServerDatabaseAsync(master.ConnectionString, container);
            var connectionString = new SqlConnectionStringBuilder(master.ConnectionString) { InitialCatalog = Database }.ConnectionString;
            return new UpgradeStore("SqlServer", connectionString, password, image, () => RemoveSqlServerAsync(container));
        }
        catch
        {
            await RemoveSqlServerAsync(container);
            throw;
        }
    }

    public ValueTask DisposeAsync() => _remove();

    // Each attempt opens a connection of its own: a pooled one that failed makes the next opens fail at once for a while.
    private static async Task CreateSqlServerDatabaseAsync(string master, string container)
    {
        var probe = new SqlConnectionStringBuilder(master) { Pooling = false, ConnectTimeout = 15 }.ConnectionString;
        var waited = Stopwatch.StartNew();
        while (true)
        {
            try
            {
                await using var connection = new SqlConnection(probe);
                await connection.OpenAsync(AcceptanceRun.Ct);
                await using var command = new SqlCommand($"CREATE DATABASE [{Database}]", connection);
                await command.ExecuteNonQueryAsync(AcceptanceRun.Ct);
                return;
            }
            catch (SqlException) when (waited.Elapsed < SqlServerStartTimeout)
            {
                await Task.Delay(1000, AcceptanceRun.Ct);
            }
            catch (SqlException exception)
            {
                throw new TimeoutException(
                    $"The SQL Server container {container} accepted no login within {SqlServerStartTimeout}: {exception.GetType().Name} {exception.Number}.",
                    exception);
            }
        }
    }

    private static async Task<bool> RedisAnswersAsync(string container)
    {
        try
        {
            var answer = await DockerAsync(null, "exec", container, "sh", "-c", """REDISCLI_AUTH="$REDIS_PASSWORD" redis-cli ping""");
            return answer.Trim() == "PONG";
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    private static string Image(string variable, string fallback) =>
        Environment.GetEnvironmentVariable(variable) is { Length: > 0 } image ? image : fallback;

    private static string NewContainerName() => $"bellhop-upgrade-{Guid.NewGuid():N}"[..32];

    // The host port Docker chose for the container's port.
    private static async Task<int> PortAsync(string container, int port)
    {
        var mapped = (await DockerAsync(null, "port", container, $"{port}/tcp")).Split('\n')[0].Trim();
        return int.Parse(mapped[(mapped.LastIndexOf(':') + 1)..], CultureInfo.InvariantCulture);
    }

    private static Task<string> DockerAsync(IReadOnlyDictionary<string, string>? environment, params string[] arguments) =>
        CommandLine.RunAsync("docker", arguments, environment: environment, timeout: TimeSpan.FromMinutes(5));

    private static ValueTask RemoveSqlServerAsync(string container)
    {
        // The test process's own pooled connections, which created the database, go with the server.
        SqlConnection.ClearAllPools();
        return RemoveAsync(container);
    }

    // Teardown: the test's token may be cancelled by now. It never throws, so it cannot hide a failure already thrown.
    private static async ValueTask RemoveAsync(string container)
    {
        try
        {
            await CommandLine.RunAsync("docker", ["rm", "--force", "--volumes", container], timeout: TimeSpan.FromMinutes(2), ct: CancellationToken.None);
        }
        catch (Exception exception) when (exception is InvalidOperationException or TimeoutException)
        {
            // The container is labelled, so a leftover one is easy to find and remove.
        }
    }
}
