using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.Extensions.DependencyInjection;

namespace Bellhop.Docs.Snippets.Operations;

/// <summary>The health check snippets, in the order an application runs them.</summary>
public static class HealthEndpoints
{
    /// <summary>Registers the Bellhop health check and maps readiness and liveness; the caller registers Bellhop.</summary>
    /// <param name="builder">The application's builder.</param>
    /// <returns>The built application.</returns>
    public static WebApplication Build(WebApplicationBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        #region health-registration
        builder.Services.AddHealthChecks().AddBellhopHealthCheck(tags: ["ready"]);
        #endregion

        var app = builder.Build();

        #region health-endpoints
        app.MapHealthChecks("/health/ready", new HealthCheckOptions { Predicate = check => check.Tags.Contains("ready") });
        // Liveness runs no check, so a store outage never restarts the pod.
        app.MapHealthChecks("/health/live", new HealthCheckOptions { Predicate = _ => false });
        #endregion

        return app;
    }
}
