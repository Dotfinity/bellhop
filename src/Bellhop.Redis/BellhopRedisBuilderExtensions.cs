using Bellhop.Redis;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using StackExchange.Redis;

#pragma warning disable IDE0130 // In the namespace of the builder it extends, so UseRedis needs no using.
namespace Bellhop;

/// <summary>Selects the Redis store for Bellhop.</summary>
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
/// lists its keys, scripts and channels. It does not yet check the server's durability and eviction settings.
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
