using Bellhop.Dashboard;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;

namespace Bellhop.Docs.Snippets.Operations;

/// <summary>The job link snippet: an order review job whose page links to the order in the application.</summary>
public static class JobLinks
{
    /// <summary>
    /// Registers the job type and maps the dashboard with a link from each of its jobs to its order; the caller registers
    /// authentication and the Operators policy.
    /// </summary>
    /// <param name="builder">The application's builder.</param>
    /// <returns>The built application.</returns>
    public static WebApplication Build(WebApplicationBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        #region job-link
        builder.Services.AddBellhop(bellhop => bellhop.AddJob<ReviewOrder, ReviewOrderHandler>());

        var app = builder.Build();
        app.MapBellhopDashboard("/jobs")
            .RequireAuthorization("Operators")
            .AddJobLink<ReviewOrder>("Open the order", job => new Uri($"https://shop.example/orders/{job.OrderId}"));
        #endregion

        return app;
    }
}
