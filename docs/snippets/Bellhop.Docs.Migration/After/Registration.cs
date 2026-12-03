using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Bellhop.Docs.Migration.After;

/// <summary>The registration snippet that replaces Hangfire's server and dashboard, wrapped in a method that gives it its builder.</summary>
public static class Registration
{
    /// <summary>Registers Bellhop on PostgreSQL with this assembly's jobs and a worker, and maps the dashboard.</summary>
    /// <param name="builder">The application's builder; the caller registers authentication and the "Admins" policy.</param>
    /// <returns>The built application.</returns>
    public static WebApplication Build(WebApplicationBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        #region bellhop-registration
        builder.Services.AddBellhop(bellhop => bellhop
            .UsePostgres(builder.Configuration.GetConnectionString("Default")!)
            .AddJobsFromAssemblyContaining<SendWelcomeEmail>()
            .AddWorker(worker => worker.Queues = ["critical", "default"]));

        var app = builder.Build();
        app.MapBellhopDashboard("/jobs").RequireAuthorization("Admins");
        #endregion

        return app;
    }
}
