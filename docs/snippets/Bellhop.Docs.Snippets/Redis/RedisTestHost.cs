using Microsoft.Extensions.DependencyInjection;

namespace Bellhop.Docs.Snippets.Redis;

/// <summary>The snippet of a test host's registration on Redis, wrapped in a method that gives it its services.</summary>
public static class RedisTestHost
{
    /// <summary>Registers Bellhop on the test's Redis server with a short lease.</summary>
    /// <param name="services">The test host's services.</param>
    /// <param name="connectionString">The test server's connection string.</param>
    public static void Register(IServiceCollection services, string connectionString)
    {
        ArgumentNullException.ThrowIfNull(services);

        #region redis-test-lease
        services.AddBellhop(bellhop => bellhop
            .UseRedis(connectionString)
            // On a new or flushed server, the first claims wait one LeaseDuration.
            .Configure(options => options.LeaseDuration = TimeSpan.FromSeconds(2))
            .AddWorker());
        #endregion
    }
}
