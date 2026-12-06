using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using Microsoft.Data.SqlClient;

namespace Bellhop.Acceptance.Tests.TestSupport;

/// <summary>
/// The store an upgrade test's or a scenario test's nodes share, empty at the start: PostgreSQL, SQL Server or Redis in a
/// Docker container of the test's own, a SQLite file in its records folder, or the in-memory store, which has no server.
/// Disposing it removes the container, also when the test was cancelled. A store on a server can be made unreachable
/// and brought back with its data (<see cref="StopAsync"/>, <see cref="StartAgainAsync"/>). A Redis server also takes
/// redis-cli commands, and can be restarted from a snapshot it saved earlier.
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

    private const string _label = "bellhop-tests=acceptance";
    private const string _database = "upgrade";

    // The shell in the container passes the password to redis-cli in its environment, so no command line holds it.
    private const string _redisCli = """REDISCLI_AUTH="$REDIS_PASSWORD" redis-cli""";

    // As the SQL Server tests wait: recovering its system databases can take minutes on a busy machine.
    private static readonly TimeSpan _sqlServerStartTimeout = TimeSpan.FromMinutes(3);
    private static readonly TimeSpan _redisStartTimeout = TimeSpan.FromSeconds(60);

    private readonly Func<ValueTask> _remove;
    private readonly Func<Task>? _stop;
    private readonly Func<Task>? _startAgain;
    private readonly string? _redisContainer;

    private UpgradeStore(
        string kind,
        string connectionString,
        string? password,
        string description,
        Func<ValueTask> remove,
        Func<Task>? stop = null,
        Func<Task>? startAgain = null,
        string? redisContainer = null)
    {
        Kind = kind;
        ConnectionString = connectionString;
        Password = password;
        Description = description;
        _remove = remove;
        _stop = stop;
        _startAgain = startAgain;
        _redisContainer = redisContainer;
    }

    /// <summary>The app's Upgrade:Store or Scenario:Store value for this store.</summary>
    public string Kind { get; }

    public string ConnectionString { get; }

    /// <summary>The password in <see cref="ConnectionString"/>; null for SQLite and the in-memory store.</summary>
    public string? Password { get; }

    /// <summary>The server's image, or the database file, for the test's record.</summary>
    public string Description { get; }

    /// <summary>Whether <see cref="StopAsync"/> can make the store unreachable: not the in-memory store, which has no server.</summary>
    public bool CanStop => _stop is not null;

    /// <summary>
    /// Makes the store unreachable until <see cref="StartAgainAsync"/>: the server's container is stopped, or the SQLite
    /// file's folder moved away, as a volume not mounted yet would be.
    /// </summary>
    public Task StopAsync() => (_stop ?? throw new NotSupportedException($"The {Kind} store has no server to stop."))();

    /// <summary>Brings the store back with its data, on the same address, and waits until it answers.</summary>
    public Task StartAgainAsync() => (_startAgain ?? throw new NotSupportedException($"The {Kind} store has no server to start."))();

    /// <summary>
    /// The Redis image's name for a records folder, such as valkey-9.1.0-alpine, when <see cref="RedisImageVariable"/>
    /// names another image than <see cref="RedisDefaultImage"/>; null for the default, whose records keep their names.
    /// </summary>
    public static string? RedisImageSuffix =>
        Image(RedisImageVariable, RedisDefaultImage) is var image && image != RedisDefaultImage
            ? image[(image.LastIndexOf('/') + 1)..].Replace(':', '-')
            : null;

    /// <summary>Runs redis-cli in the Redis server's container, signed in with its password, and returns what it writes.</summary>
    public Task<string> RedisCliAsync(params string[] arguments) =>
        DockerAsync(null, ["exec", RedisContainer, "sh", "-c", _redisCli + " \"$@\"", "redis-cli", .. arguments]);

    /// <summary>Saves the Redis server's data now, as a backup taken at this moment, under <paramref name="snapshot"/>.</summary>
    public async Task SaveRedisSnapshotAsync(string snapshot)
    {
        (await RedisCliAsync("save")).Trim().Should().Be("OK", "the server saves its snapshot");
        await DockerAsync(null, "exec", RedisContainer, "cp", "/data/dump.rdb", $"/data/{snapshot}");
    }

    /// <summary>
    /// Restores the snapshot <see cref="SaveRedisSnapshotAsync"/> saved, as an operator restores a backup: the server is
    /// stopped without saving, as it keeps nothing on disk by itself, and started again on the snapshot, on the same
    /// address. Its data is then the snapshot's, and every later write is gone.
    /// </summary>
    public async Task RestartRedisFromSnapshotAsync(string snapshot)
    {
        await DockerAsync(null, "exec", RedisContainer, "cp", $"/data/{snapshot}", "/data/dump.rdb");
        await DockerAsync(null, "stop", "-t", "5", RedisContainer);
        await DockerAsync(null, "start", RedisContainer);
        await WaitForRedisAsync(RedisContainer, Description);
    }

    /// <summary>A PostgreSQL server as the acceptance run starts one, with an empty database.</summary>
    public static async Task<UpgradeStore> StartPostgresAsync()
    {
        var postgres = await ClockedPostgres.StartAsync();
        try
        {
            var connectionString = await postgres.CreateDatabaseAsync(_database);
            return new UpgradeStore("Postgres", connectionString, postgres.Password, ClockedPostgres.BaseImage, postgres.DisposeAsync, postgres.StopAsync, postgres.StartAgainAsync);
        }
        catch
        {
            await postgres.DisposeAsync();
            throw;
        }
    }

    /// <summary>The in-memory store: no server and no connection string, as the one node keeps its jobs in its process.</summary>
    public static UpgradeStore InMemory() => new("InMemory", "", null, "in the node's process", () => ValueTask.CompletedTask);

    /// <summary>A new SQLite database file in a folder of its own in <paramref name="records"/>, so it stays for the test's record.</summary>
    public static Task<UpgradeStore> StartSqliteAsync(string records)
    {
        var folder = Directory.CreateDirectory(Path.Combine(records, "store")).FullName;
        var away = folder + "-unreachable";
        var file = Path.Combine(folder, _database + ".db");
        var connectionString = new DbConnectionStringBuilder { ["Data Source"] = file }.ConnectionString;
        return Task.FromResult(new UpgradeStore(
            "Sqlite",
            connectionString,
            null,
            file,
            () => ValueTask.CompletedTask,
            () => Task.Run(() => Directory.Move(folder, away)),
            () => Task.Run(() => Directory.Move(away, folder))));
    }

    /// <summary>A Redis server in a container, keeping nothing on disk, with a password.</summary>
    public static async Task<UpgradeStore> StartRedisAsync()
    {
        var image = Image(RedisImageVariable, RedisDefaultImage);
        var password = "upgrade-pw-" + RandomNumberGenerator.GetHexString(16, lowercase: true);
        var container = NewContainerName();
        var secret = new Dictionary<string, string> { ["REDIS_PASSWORD"] = password };
        var port = ClockedPostgres.FreePort();
        try
        {
            // The password is named only, so docker reads it from its own environment and no command line on this machine
            // holds it; inside the container the shell expands it into redis-server's arguments, which only that
            // container, the test's own, can see. Valkey's images have redis-server and redis-cli too, as links to
            // valkey-server and valkey-cli.
            await DockerAsync(
                secret,
                "run", "--detach", "--name", container, "--label", _label, "--publish", $"127.0.0.1:{port}:6379", "--env", "REDIS_PASSWORD",
                image, "sh", "-c", """exec redis-server --save "" --appendonly no --requirepass "$REDIS_PASSWORD" """);
            await WaitForRedisAsync(container, image);
            return new UpgradeStore(
                "Redis",
                $"127.0.0.1:{port},password={password}",
                password,
                image,
                () => RemoveAsync(container),
                async () =>
                {
                    // The server keeps nothing on disk by itself, so the stop saves a snapshot first, as a server with
                    // persistence would at its shutdown, and the restart loads it.
                    await DockerAsync(null, "exec", container, "sh", "-c", _redisCli + " save");
                    await DockerAsync(null, "stop", "-t", "5", container);
                },
                async () =>
                {
                    await DockerAsync(null, "start", container);
                    await WaitForRedisAsync(container, image);
                },
                container);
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
        var port = ClockedPostgres.FreePort();
        try
        {
            await DockerAsync(
                new Dictionary<string, string> { ["MSSQL_SA_PASSWORD"] = password },
                "run", "--detach", "--name", container, "--label", _label, "--publish", $"127.0.0.1:{port}:1433",
                "--env", "ACCEPT_EULA=Y", "--env", "MSSQL_SA_PASSWORD",
                // The server takes 80% of the machine's memory for its buffer pool by default.
                "--env", "MSSQL_MEMORY_LIMIT_MB=2048",
                image);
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
            await RunWhenSqlServerAnswersAsync(master.ConnectionString, $"CREATE DATABASE [{_database}]", container);
            var connectionString = new SqlConnectionStringBuilder(master.ConnectionString) { InitialCatalog = _database }.ConnectionString;
            return new UpgradeStore(
                "SqlServer",
                connectionString,
                password,
                image,
                () => RemoveSqlServerAsync(container),
                async () =>
                {
                    await DockerAsync(null, "stop", "-t", "10", container);
                    SqlConnection.ClearAllPools();
                },
                async () =>
                {
                    await DockerAsync(null, "start", container);
                    await RunWhenSqlServerAnswersAsync(connectionString, "SELECT 1", container);
                });
        }
        catch
        {
            await RemoveSqlServerAsync(container);
            throw;
        }
    }

    public ValueTask DisposeAsync() => _remove();

    // Each attempt opens a connection of its own: a pooled one that failed makes the next opens fail at once for a while.
    private static async Task RunWhenSqlServerAnswersAsync(string connectionString, string sql, string container)
    {
        var probe = new SqlConnectionStringBuilder(connectionString) { Pooling = false, ConnectTimeout = 15 }.ConnectionString;
        var waited = Stopwatch.StartNew();
        while (true)
        {
            try
            {
                await using var connection = new SqlConnection(probe);
                await connection.OpenAsync(AcceptanceRun.Ct);
                await using var command = new SqlCommand(sql, connection);
                await command.ExecuteNonQueryAsync(AcceptanceRun.Ct);
                return;
            }
            catch (SqlException) when (waited.Elapsed < _sqlServerStartTimeout)
            {
                await Task.Delay(1000, AcceptanceRun.Ct);
            }
            catch (SqlException exception)
            {
                throw new TimeoutException(
                    $"The SQL Server container {container} accepted no login within {_sqlServerStartTimeout}: {exception.GetType().Name} {exception.Number}.",
                    exception);
            }
        }
    }

    private static async Task WaitForRedisAsync(string container, string image)
    {
        var waited = Stopwatch.StartNew();
        while (!await RedisAnswersAsync(container))
        {
            if (waited.Elapsed > _redisStartTimeout)
            {
                throw new TimeoutException($"The Redis container {container} ({image}) did not answer PING within {_redisStartTimeout}.");
            }

            await Task.Delay(250, AcceptanceRun.Ct);
        }
    }

    private static async Task<bool> RedisAnswersAsync(string container)
    {
        try
        {
            var answer = await DockerAsync(null, "exec", container, "sh", "-c", _redisCli + " ping");
            return answer.Trim() == "PONG";
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    private string RedisContainer => _redisContainer ?? throw new NotSupportedException($"The {Kind} store is not a Redis server.");

    private static string Image(string variable, string fallback) =>
        Environment.GetEnvironmentVariable(variable) is { Length: > 0 } image ? image : fallback;

    private static string NewContainerName() => $"bellhop-upgrade-{Guid.NewGuid():N}"[..32];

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
