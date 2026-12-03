using Bellhop.Dashboard;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;

namespace Bellhop.Docs.Snippets.Operations;

/// <summary>The launch editor snippet: a job type whose launch form is an editor module of the application's own.</summary>
public static class LaunchEditors
{
    /// <summary>
    /// Registers the job type and maps the dashboard with an editor for it, served from the application's static files;
    /// the caller registers authentication and the Operators policy.
    /// </summary>
    /// <param name="builder">The application's builder.</param>
    /// <returns>The built application.</returns>
    public static WebApplication Build(WebApplicationBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        #region launch-editor
        builder.Services.AddBellhop(bellhop => bellhop.AddJob<SendReport, SendReportHandler>());

        var app = builder.Build();
        app.UseStaticFiles();
        app.MapBellhopDashboard("/jobs")
            .RequireAuthorization("Operators")
            .AddLaunchEditor<SendReport>("/js/send-report-editor.js");
        #endregion

        return app;
    }
}
