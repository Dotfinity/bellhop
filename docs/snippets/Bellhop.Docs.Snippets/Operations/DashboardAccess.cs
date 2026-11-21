using Bellhop.Dashboard;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;

namespace Bellhop.Docs.Snippets.Operations;

/// <summary>The dashboard access snippets, in the order an application runs them.</summary>
public static class DashboardAccess
{
    /// <summary>
    /// Registers the view and operate policies and maps the dashboard behind them; the caller registers Bellhop and
    /// authentication.
    /// </summary>
    /// <param name="builder">The application's builder.</param>
    /// <returns>The built application.</returns>
    public static WebApplication Build(WebApplicationBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        #region dashboard-policies
        builder.Services.AddAuthorization(options =>
        {
            options.AddPolicy("JobsViewers", policy => policy.RequireRole("Support", "Admins"));
            options.AddPolicy("JobsOperators", policy => policy.RequireRole("Admins"));
        });
        #endregion

        var app = builder.Build();

        #region dashboard-permission-policies
        app.MapBellhopDashboard("/jobs").RequirePermissionPolicies("JobsViewers", "JobsOperators");
        #endregion

        return app;
    }

    /// <summary>
    /// Maps the dashboard with view and operate granted by role; the caller registers Bellhop and authentication.
    /// </summary>
    /// <param name="builder">The application's builder.</param>
    /// <returns>The built application.</returns>
    public static WebApplication BuildWithRoles(WebApplicationBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.Services.AddAuthorization();
        var app = builder.Build();

        #region dashboard-roles
        app.MapBellhopDashboard("/jobs")
            .RequireRole(DashboardPermission.View, "Support")
            .RequireRole(DashboardPermission.Operate, "Admins");
        #endregion

        return app;
    }
}
