using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;

namespace Bellhop.Docs.Snippets.Recipes;

/// <summary>The snippet that adds the lock middleware, wrapped in a method that gives it its builder.</summary>
public static class LockRegistration
{
    /// <summary>Adds the lock middleware for the job types that carry a <see cref="LockAttribute"/>.</summary>
    /// <param name="builder">The application's builder.</param>
    public static void Register(WebApplicationBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        #region lock-registration
        // Register an IDistributedLockProvider from the DistributedLock family, such as DistributedLock.Postgres, too.
        builder.Services.AddBellhop(bellhop => bellhop.UseMiddleware<LockMiddleware>(jobType => jobType.IsDefined(typeof(LockAttribute), inherit: false)));
        #endregion
    }
}
