using Bellhop.Redis;
using Bellhop.Redis.Notifications;
using Bellhop.Redis.Server;
using Bellhop.Redis.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using StackExchange.Redis;

#pragma warning disable IDE0130 // In the namespace of the builder it extends, so UseRedis needs no using.
namespace Bellhop;

/// <summary>
/// Selects the Redis store for Bellhop, or adds Redis notifications to another store
/// (<see cref="UseRedisNotifications(BellhopBuilder, string, Action{RedisNotificationOptions})"/>).
/// </summary>
/// <remarks>
/// <para>
/// The store works on Redis and Redis-compatible servers through StackExchange.Redis, in database 0, with every key under
/// a prefix, "bellhop:" by default (<see cref="RedisStoreOptions.KeyPrefix"/>). docs/redis-key-layout.md documents the
/// keys and their layout version, which the node records and upgrades when the host starts while
/// <c>Bellhop:AutoMigrate</c> is on, its default.
/// </para>
/// <para>
/// Registering does no I/O: the store is created, and its options checked, when the host starts. The store works in the
/// node's namespace (<see cref="BellhopOptions.Namespace"/>), and its default <see cref="BellhopOptions.PayloadHardLimit"/>
/// is 256 KB rather than 1 MB, as Redis keeps every payload in memory; a configured limit still applies.
/// </para>
/// <para>
/// The store runs every part of the job lifecycle, each state change as one Lua script; docs/redis-key-layout.md
/// lists its keys, scripts and channels.
/// </para>
/// <para>
/// On every connection, and again after a lost connection or a failover, the store identifies the server's family and
/// version with HELLO and INFO and probes scripting with a trivial script before any other call; the startup summary
/// names the server. A node does not start on a server that cannot run scripts, or whose maxmemory-policy is anything but
/// noeviction, as eviction can silently delete job data. The store warns when the server writes no append-only file, so
/// acknowledged jobs can be lost in a crash, and notes that replication is asynchronous when replicas are connected; a
/// running node that reconnects to an evicting server logs an error. The health check reports the server's persistence
/// mode and memory use, and Degraded above <see cref="RedisStoreOptions.MemoryDegradedShare"/> of its maxmemory.
/// </para>
/// <para>
/// Worker nodes keep a generation marker in each namespace and move it forward every
/// <see cref="RedisStoreOptions.RecurringReconcileInterval"/>. A worker that finds it missing or older than the value it
/// saw, after a flush, a restore from an older copy or a failover to a lagging replica, logs StoreWasReset (4315); every
/// worker then pauses claims and recurring occurrences while it writes its registration and code-defined recurring jobs
/// again, for one LeaseDuration after that started, and the health check reports Degraded meanwhile. The first worker
/// on a new server pauses the same way without a report. Nodes without the worker never write the marker, so on a server
/// only they use nothing is claimed.
/// </para>
/// <para>
/// The store reads INFO and CONFIG GET, which StackExchange.Redis sends only with allowAdmin: it sets allowAdmin on the
/// multiplexer it opens. On a multiplexer the application gives it without allowAdmin, it reads INFO through a script
/// and cannot read CONFIG, so a setting INFO lacks is logged as unknown.
/// </para>
/// </remarks>
public static class BellhopRedisBuilderExtensions
{
    /// <summary>
    /// Uses Redis as Bellhop's store, through a multiplexer the store opens from <paramref name="connectionString"/>, owns
    /// and disposes with itself. Use this when the application has no multiplexer of its own for this server.
    /// </summary>
    /// <param name="builder">The Bellhop builder.</param>
    /// <param name="connectionString">
    /// The StackExchange.Redis connection string. It must not name a default database other than 0; it is never logged.
    /// </param>
    /// <param name="configure">Sets the store's options, or null for the defaults.</param>
    /// <returns>The builder.</returns>
    /// <exception cref="ArgumentException"><paramref name="connectionString"/> is empty or white space.</exception>
    /// <exception cref="InvalidOperationException">A store is already configured.</exception>
    public static BellhopBuilder UseRedis(
        this BellhopBuilder builder, string connectionString, Action<RedisStoreOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        return UseRedis(builder, _ => new RedisConnection(connectionString), configure);
    }

    /// <summary>
    /// Uses Redis as Bellhop's store, through <paramref name="multiplexer"/>, which the store shares with the application
    /// and never disposes. The store always uses database 0 on it, whatever its default database.
    /// </summary>
    /// <param name="builder">The Bellhop builder.</param>
    /// <param name="multiplexer">The application's multiplexer.</param>
    /// <param name="configure">Sets the store's options, or null for the defaults.</param>
    /// <returns>The builder.</returns>
    /// <exception cref="InvalidOperationException">A store is already configured.</exception>
    public static BellhopBuilder UseRedis(
        this BellhopBuilder builder, IConnectionMultiplexer multiplexer, Action<RedisStoreOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(multiplexer);
        return UseRedis(builder, _ => new RedisConnection(multiplexer), configure);
    }

    /// <summary>
    /// Uses Redis as Bellhop's store, through the <see cref="IConnectionMultiplexer"/> registered in the application's
    /// services, which the store shares and never disposes, so it opens no connection of its own. The store always uses
    /// database 0 on it, whatever its default database.
    /// </summary>
    /// <remarks>
    /// The host's start fails when no <see cref="IConnectionMultiplexer"/> is registered. To use another server than the
    /// registered multiplexer's, pass a connection string or a multiplexer instead: an argument always wins.
    /// </remarks>
    /// <param name="builder">The Bellhop builder.</param>
    /// <param name="configure">Sets the store's options, or null for the defaults.</param>
    /// <returns>The builder.</returns>
    /// <exception cref="InvalidOperationException">A store is already configured.</exception>
    public static BellhopBuilder UseRedis(this BellhopBuilder builder, Action<RedisStoreOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        return UseRedis(builder, static services => new RedisConnection(services.GetService<IConnectionMultiplexer>()
            ?? throw new InvalidOperationException(
                "UseRedis was called without a connection string or a multiplexer, so the Bellhop Redis store uses the " +
                "IConnectionMultiplexer registered in the application's services, but none is registered. Register one, " +
                "or pass a connection string or a multiplexer to UseRedis.")),
            configure);
    }

    /// <summary>
    /// Wakes idle nodes through Redis when work arrives in a store that keeps its jobs elsewhere, such as the PostgreSQL,
    /// SQL Server or SQLite store, through a multiplexer Bellhop opens from <paramref name="connectionString"/>, owns and
    /// disposes with the store.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A store write that makes work available publishes a wake-up on Redis, and every node's wait for work also ends on
    /// the wake-ups the others publish, so a node claims at once rather than at its next poll. The configured store stays
    /// the only source of truth: Bellhop sends Redis only PUBLISH, SUBSCRIBE and UNSUBSCRIBE, never reads or writes a
    /// key, and a claim reads the store as a poll does. docs/redis-key-layout.md, under "Channels", names the channels.
    /// </para>
    /// <para>
    /// Redis never delays or fails a store call: the publish runs after the call, and a failed one is logged once per
    /// outage (WakeupNotPublished, 4330). While Redis is unavailable the nodes find work by polling the store at
    /// PollInterval, as without Redis; nothing checks Redis when the host starts. A job created in the application's own
    /// transaction publishes nothing, as Bellhop does not see the commit: it is found at the next poll.
    /// </para>
    /// <para>
    /// It works with whichever store is configured, before or after this call, but not with <c>UseRedis</c>, whose store
    /// wakes its nodes itself: the host's start then fails. Registering does no I/O.
    /// </para>
    /// </remarks>
    /// <param name="builder">The Bellhop builder.</param>
    /// <param name="connectionString">
    /// The StackExchange.Redis connection string; it is never logged. Its default database does not matter, as pub/sub
    /// is server-wide.
    /// </param>
    /// <param name="configure">Sets the notifications' options, or null for the defaults.</param>
    /// <returns>The builder.</returns>
    /// <exception cref="ArgumentException"><paramref name="connectionString"/> is empty or white space.</exception>
    /// <exception cref="InvalidOperationException">Redis notifications are already configured.</exception>
    public static BellhopBuilder UseRedisNotifications(
        this BellhopBuilder builder, string connectionString, Action<RedisNotificationOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        return UseRedisNotifications(builder, _ => RedisConnection.ForNotifications(connectionString), configure);
    }

    /// <summary>
    /// Wakes idle nodes through Redis when work arrives in a store that keeps its jobs elsewhere, as
    /// <see cref="UseRedisNotifications(BellhopBuilder, string, Action{RedisNotificationOptions})"/> does, through
    /// <paramref name="multiplexer"/>, which Bellhop shares with the application and never disposes.
    /// </summary>
    /// <remarks>
    /// The multiplexer is used as the application configured it: its own connect may read StackExchange.Redis's
    /// tie-breaker key, which Bellhop's own multiplexer is configured not to.
    /// </remarks>
    /// <param name="builder">The Bellhop builder.</param>
    /// <param name="multiplexer">The application's multiplexer.</param>
    /// <param name="configure">Sets the notifications' options, or null for the defaults.</param>
    /// <returns>The builder.</returns>
    /// <exception cref="InvalidOperationException">Redis notifications are already configured.</exception>
    public static BellhopBuilder UseRedisNotifications(
        this BellhopBuilder builder, IConnectionMultiplexer multiplexer, Action<RedisNotificationOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(multiplexer);
        return UseRedisNotifications(builder, _ => new RedisConnection(multiplexer), configure);
    }

    /// <summary>
    /// Wakes idle nodes through Redis when work arrives in a store that keeps its jobs elsewhere, as
    /// <see cref="UseRedisNotifications(BellhopBuilder, string, Action{RedisNotificationOptions})"/> does, through the
    /// <see cref="IConnectionMultiplexer"/> registered in the application's services, which Bellhop shares and never
    /// disposes.
    /// </summary>
    /// <remarks>
    /// The host's start fails when no <see cref="IConnectionMultiplexer"/> is registered. To use another server than the
    /// registered multiplexer's, pass a connection string or a multiplexer instead: an argument always wins.
    /// </remarks>
    /// <param name="builder">The Bellhop builder.</param>
    /// <param name="configure">Sets the notifications' options, or null for the defaults.</param>
    /// <returns>The builder.</returns>
    /// <exception cref="InvalidOperationException">Redis notifications are already configured.</exception>
    public static BellhopBuilder UseRedisNotifications(this BellhopBuilder builder, Action<RedisNotificationOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        return UseRedisNotifications(builder, static services => new RedisConnection(services.GetService<IConnectionMultiplexer>()
            ?? throw new InvalidOperationException(
                "UseRedisNotifications was called without a connection string or a multiplexer, so Bellhop's Redis " +
                "notifications use the IConnectionMultiplexer registered in the application's services, but none is " +
                "registered. Register one, or pass a connection string or a multiplexer to UseRedisNotifications.")),
            configure);
    }

    private static BellhopBuilder UseRedisNotifications(
        BellhopBuilder builder, Func<IServiceProvider, RedisConnection> connect, Action<RedisNotificationOptions>? configure)
    {
        var options = new RedisNotificationOptions();
        configure?.Invoke(options);
        return builder.DecorateStore(
            (services, store, ownsStore) => new RedisNotifyingJobStore(
                store,
                ownsStore,
                connect(services),
                options,
                services.GetRequiredService<IOptions<BellhopOptions>>().Value.Namespace,
                services.GetService<ILoggerFactory>() ?? NullLoggerFactory.Instance),
            "the Redis notifications of UseRedisNotifications");
    }

    private static BellhopBuilder UseRedis(
        BellhopBuilder builder, Func<IServiceProvider, RedisConnection> connect, Action<RedisStoreOptions>? configure)
    {
        var options = new RedisStoreOptions();
        configure?.Invoke(options);
        return builder.UseStore(
            services =>
            {
                var bellhop = services.GetRequiredService<IOptions<BellhopOptions>>().Value;
                return new RedisJobStore(
                    connect(services),
                    options,
                    services.GetRequiredService<TimeProvider>(),
                    services.GetService<ILoggerFactory>() ?? NullLoggerFactory.Instance,
                    bellhop.Namespace,
                    bellhop);
            },
            "the Redis store",
            RedisJobStore.DefaultPayloadHardLimit);
    }
}
