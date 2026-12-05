using System.Globalization;
using StackExchange.Redis;

namespace Bellhop.Redis.Server;

/// <summary>
/// The store's multiplexer: one it opens from a connection string and owns, or one the application gave it, which it
/// only borrows. It connects on first use, never while services are registered, and disposes only a multiplexer it
/// opened.
/// </summary>
/// <remarks>
/// <para>
/// The store keeps every key in database 0. A connection string that names another default database is refused, so
/// the setting is never silently ignored; a borrowed multiplexer's default database is the application's, and the store
/// uses database 0 on it all the same. A connection for Redis notifications (<see cref="ForNotifications"/>) refuses
/// none, as pub/sub belongs to no database.
/// </para>
/// <para>
/// A connect that fails leaves nothing behind: the next call connects again. The connection string is never logged or
/// put in a message, as it may hold a password. Thread-safe.
/// </para>
/// </remarks>
internal sealed class RedisConnection : IAsyncDisposable, IDisposable
{
    /// <summary>The only database the store uses.</summary>
    public const int Database = 0;

    private readonly ConfigurationOptions? _configuration;
    private readonly IConnectionMultiplexer? _borrowed;
    private readonly Lock _gate = new();
    private Task<ConnectionMultiplexer>? _connecting;
    private bool _disposed;

    /// <summary>A connection that opens, and owns, a multiplexer of its own. Does no I/O.</summary>
    /// <param name="connectionString">The StackExchange.Redis connection string.</param>
    /// <exception cref="ArgumentException">
    /// The connection string is blank, cannot be read, or names a default database other than 0.
    /// </exception>
    public RedisConnection(string connectionString)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        var configuration = Parse(connectionString, "UseRedis");
        if (configuration.DefaultDatabase is { } database && database != Database)
        {
            var named = database.ToString(CultureInfo.InvariantCulture);
            throw new ArgumentException(
                $"The Redis connection string given to UseRedis sets defaultDatabase={named}, but the Bellhop store keeps its " +
                "keys in database 0 only, as a Redis Cluster and many Redis-compatible servers have no other. Remove " +
                "defaultDatabase from the connection string or set it to 0. (The connection string is not repeated here, as " +
                "it may hold a password.)",
                nameof(connectionString));
        }

        _configuration = configuration;
    }

    /// <summary>A connection that opens, and owns, a multiplexer of its own, for publishes and subscriptions only.</summary>
    /// <remarks>
    /// Any default database is accepted, as pub/sub is server-wide. The multiplexer gets no tie-breaker key, so its
    /// connect reads no key: the client otherwise sends a GET of one to every server.
    /// </remarks>
    /// <param name="connectionString">The StackExchange.Redis connection string.</param>
    /// <exception cref="ArgumentException">The connection string is blank or cannot be read.</exception>
    public static RedisConnection ForNotifications(string connectionString)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        var configuration = Parse(connectionString, "UseRedisNotifications");
        configuration.TieBreaker = "";
        return new RedisConnection(configuration);
    }

    private RedisConnection(ConfigurationOptions configuration) => _configuration = configuration;

    // StackExchange.Redis quotes what it could not read ("Keyword 'x' requires an integer value; the value 'y' ..."),
    // and a password holding a comma reads as further keywords, so its message, and the exception that carries it, may
    // hold part of the password: neither is kept.
    private static ConfigurationOptions Parse(string connectionString, string method)
    {
        try
        {
            return ConfigurationOptions.Parse(connectionString);
        }
        catch (ArgumentException)
        {
#pragma warning disable MA0054 // The caught exception's message would show the connection string, password included.
            throw new ArgumentException(
                $"The Redis connection string given to {method} cannot be read: StackExchange.Redis refused one of its " +
                "keywords or values. Check it against StackExchange.Redis's configuration options: endpoints and " +
                "keyword=value pairs separated by commas. (The connection string and the client's own message are not " +
                "repeated here, as they may hold a password.)",
                nameof(connectionString));
#pragma warning restore MA0054
        }
    }

    /// <summary>A connection over the application's multiplexer, which it never disposes. Does no I/O.</summary>
    /// <param name="multiplexer">The application's multiplexer.</param>
    public RedisConnection(IConnectionMultiplexer multiplexer)
    {
        ArgumentNullException.ThrowIfNull(multiplexer);
        _borrowed = multiplexer;
    }

    /// <summary>Whether the connection opened its multiplexer itself, and so disposes it.</summary>
    public bool OwnsMultiplexer => _borrowed is null;

    /// <summary>The multiplexer, connecting first when this connection owns one and has not connected yet.</summary>
    /// <param name="ct">Ends the wait for the connect, which goes on and serves the next call.</param>
    /// <exception cref="ObjectDisposedException">The connection was disposed.</exception>
    /// <exception cref="RedisConnectionException">The server could not be reached; the next call tries again.</exception>
    public async Task<IConnectionMultiplexer> GetMultiplexerAsync(CancellationToken ct)
    {
        if (_borrowed is not null)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return _borrowed;
        }

        Task<ConnectionMultiplexer> connecting;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_connecting is null || _connecting.IsFaulted || _connecting.IsCanceled)
            {
                // Set by the constructor of every connection that borrows no multiplexer. Cloned, as the client keeps
                // and may change the options it connects with.
                var configuration = _configuration!.Clone();

                // The client refuses INFO and CONFIG without allowAdmin, and the store reads the server's persistence,
                // eviction policy and memory with them. Only the store's own code sends on this multiplexer.
                configuration.AllowAdmin = true;
                _connecting = ConnectionMultiplexer.ConnectAsync(configuration);
                ObserveFailure(_connecting);
            }

            connecting = _connecting;
        }

        return await connecting.WaitAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Database 0 of the multiplexer.</summary>
    /// <param name="ct">Ends the wait for the connect.</param>
    public async Task<IDatabase> GetDatabaseAsync(CancellationToken ct) =>
        (await GetMultiplexerAsync(ct).ConfigureAwait(false)).GetDatabase(Database);

    /// <summary>
    /// Disposes the multiplexer this connection opened, also one still connecting once it has; a borrowed one is left
    /// to the application. Every call after the first does nothing.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        if (TakeOwnedForDisposeAsync() is { } connecting)
        {
            if (connecting.IsCompletedSuccessfully)
            {
                await connecting.Result.DisposeAsync().ConfigureAwait(false);
            }
            else
            {
                DisposeWhenConnected(connecting);
            }
        }
    }

    /// <summary>As <see cref="DisposeAsync"/>.</summary>
    public void Dispose()
    {
        if (TakeOwnedForDisposeAsync() is { } connecting)
        {
            if (connecting.IsCompletedSuccessfully)
            {
                connecting.Result.Dispose();
            }
            else
            {
                DisposeWhenConnected(connecting);
            }
        }
    }

    private Task<ConnectionMultiplexer>? TakeOwnedForDisposeAsync()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return null;
            }

            _disposed = true;
            var connecting = _connecting;
            _connecting = null;
            return _borrowed is null ? connecting : null;
        }
    }

    // A caller whose ct ended its wait, or a dispose during the connect, leaves no one to await a connect that then
    // fails; the next call reports the failure of its own connect, so this one's is only marked as observed.
    private static void ObserveFailure(Task<ConnectionMultiplexer> connecting) =>
        _ = connecting.ContinueWith(
            static task => _ = task.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);

    // A connect still running when the store is disposed would otherwise leave its multiplexer, and its sockets, open.
    private static void DisposeWhenConnected(Task<ConnectionMultiplexer> connecting) =>
        _ = connecting.ContinueWith(
            static task => task.Result.Dispose(),
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnRanToCompletion | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
}
