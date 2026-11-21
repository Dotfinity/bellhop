using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using OpenTelemetry.Metrics;

namespace Bellhop.Docs.Snippets.Prometheus;

/// <summary>The Prometheus page's two snippets, in the order an application runs them.</summary>
public static class PrometheusSetup
{
    /// <summary>Exports Bellhop's meter to Prometheus and maps the scraping endpoint; the caller registers Bellhop.</summary>
    /// <param name="builder">The application's builder.</param>
    /// <returns>The built application.</returns>
    public static WebApplication Build(WebApplicationBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        #region prometheus-metrics
        builder.Services.AddOpenTelemetry().WithMetrics(metrics => metrics.AddMeter("Bellhop").AddPrometheusExporter());
        #endregion

        var app = builder.Build();

        #region prometheus-endpoint
        app.MapPrometheusScrapingEndpoint();
        #endregion

        return app;
    }
}
