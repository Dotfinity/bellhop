using System.Security.Cryptography;
using StackExchange.Redis;

namespace Bellhop.Benchmarks.Tests.Harness;

/// <summary>
/// A key prefix of its own for one measure on the benchmark's Redis server, whose keys the scope deletes when disposed,
/// so measures never share keys or leave them behind.
/// </summary>
public sealed class RedisScope : IAsyncDisposable
{
    private static readonly TimeSpan _serverWait = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan _retryStep = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan _cleanupWait = TimeSpan.FromSeconds(30);
    private const int _deleteBatch = 500;

    private readonly ConnectionMultiplexer _admin;

    private RedisScope(ConnectionMultiplexer admin, string connectionString, string keyPrefix, ServerVersion version)
    {
        _admin = admin;
        ConnectionString = connectionString;
        KeyPrefix = keyPrefix;
        Kind = version.Kind;
        Version = version.Text;
    }

    public string ConnectionString { get; }

    /// <summary>The measure's key prefix: bench:, 8 random hex digits and a colon, with no brace or glob character.</summary>
    public string KeyPrefix { get; }

    /// <summary>Redis or Valkey.</summary>
    public string Kind { get; }

    public string Version { get; }

    /// <summary>
    /// Waits up to 60 s for the server to accept a connection, as a container may still be starting, and reads its
    /// version from INFO server.
    /// </summary>
    public static async Task<RedisScope> OpenAsync(string connectionString, CancellationToken ct)
    {
        ConfigurationOptions options;
        try
        {
            options = ConfigurationOptions.Parse(connectionString);
        }
        catch (ArgumentException)
        {
            // The parser's message can quote the string's keywords and values, the password among them.
#pragma warning disable MA0054 // The caught exception's message would show the connection string, password included.
            throw new InvalidOperationException($"{BenchmarkSettings.RedisVariable} is not a valid StackExchange.Redis connection string.");
#pragma warning restore MA0054
        }

        // INFO needs admin mode; each attempt fails fast so the loop, not the client, decides how long to wait.
        options.AllowAdmin = true;
        options.AbortOnConnectFail = true;
        var admin = await ConnectAsync(options, ct);
        try
        {
            var server = admin.GetServer(admin.GetEndPoints()[0]);
            var info = (await server.InfoAsync("server")).SelectMany(g => g).ToDictionary(e => e.Key, e => e.Value, StringComparer.Ordinal);
            var prefix = $"bench:{RandomNumberGenerator.GetHexString(8, lowercase: true)}:";
            return new RedisScope(admin, connectionString, prefix, ReadVersion(info));
        }
        catch
        {
            await admin.DisposeAsync();
            throw;
        }
    }

    /// <summary>The server's family and version from INFO server's fields; a Valkey server also reports redis_version.</summary>
    public static ServerVersion ReadVersion(IReadOnlyDictionary<string, string> info)
    {
        ArgumentNullException.ThrowIfNull(info);
        var redis = info.TryGetValue("redis_version", out var r) ? r : "unknown";
        return info.TryGetValue("valkey_version", out var valkey)
            ? new ServerVersion("Valkey", $"{valkey} (redis_version {redis})")
            : new ServerVersion("Redis", redis);
    }

    public ServerInfo Server(BenchmarkSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return new ServerInfo(Kind, Version, settings.Describe("BELLHOP_BENCH_REDIS_IMAGE"), settings.Describe("BELLHOP_BENCH_SERVER_LOCATION"));
    }

    public async ValueTask DisposeAsync()
    {
        // Bounded, and apart from the test's token, so a cancelled or failed measure still deletes its keys.
        using var cleanup = new CancellationTokenSource(_cleanupWait, BenchmarkRun.Time);
        try
        {
            var database = _admin.GetDatabase();
            var server = _admin.GetServer(_admin.GetEndPoints()[0]);
            var batch = new List<object>(_deleteBatch);
            await foreach (var key in server.KeysAsync(database: database.Database, pattern: KeyPrefix + "*", pageSize: 1000).WithCancellation(cleanup.Token))
            {
                batch.Add(key);
                if (batch.Count == _deleteBatch)
                {
                    await database.ExecuteAsync("UNLINK", batch).WaitAsync(cleanup.Token);
                    batch.Clear();
                }
            }

            if (batch.Count > 0)
            {
                await database.ExecuteAsync("UNLINK", batch).WaitAsync(cleanup.Token);
            }
        }
        catch (Exception exception)
        {
            // Keys left behind cost a manual delete; throwing would hide the measure's own result or failure.
            BenchmarkRun.ReportCleanupFailure($"The keys under {KeyPrefix} were not all deleted", exception);
        }
        finally
        {
            await _admin.DisposeAsync();
        }
    }

    private static async Task<ConnectionMultiplexer> ConnectAsync(ConfigurationOptions options, CancellationToken ct)
    {
        var time = BenchmarkRun.Time;
        var waitStarted = time.GetTimestamp();
        while (true)
        {
            try
            {
                return await ConnectionMultiplexer.ConnectAsync(options);
            }
            catch (RedisConnectionException) when (time.GetElapsedTime(waitStarted) < _serverWait)
            {
                await Task.Delay(_retryStep, time, ct);
            }
            catch (RedisConnectionException exception)
            {
                throw new InvalidOperationException(
                    $"The Redis server of {BenchmarkSettings.RedisVariable} accepted no connection within {_serverWait.TotalSeconds:0} s.", exception);
            }
        }
    }
}
