using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Bellhop.Docs.Snippets.Redis;

/// <summary>The Redis store's registration snippet, wrapped in a method that gives it its builder.</summary>
public static class RedisRegistration
{
    /// <summary>Registers Bellhop on Redis with a worker in this process.</summary>
    /// <param name="builder">The application's builder.</param>
    public static void Register(WebApplicationBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        #region redis-registration
        builder.Services.AddBellhop(bellhop => bellhop
            .UseRedis(builder.Configuration.GetConnectionString("Redis")!)
            .AddWorker());
        #endregion
    }
}
