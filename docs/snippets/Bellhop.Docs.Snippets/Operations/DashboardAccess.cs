using Bellhop.Dashboard.Security;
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

    /// <summary>
    /// Maps the dashboard behind basic authentication, with the users in the configuration's Bellhop:Dashboard:BasicAuth
    /// section; the caller registers Bellhop.
    /// </summary>
    /// <param name="builder">The application's builder.</param>
    /// <returns>The built application.</returns>
    public static WebApplication BuildWithBasicAuth(WebApplicationBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        var app = builder.Build();

        #region dashboard-basic-auth
        app.MapBellhopDashboard("/jobs").RequireBasicAuth();
        #endregion

        return app;
    }

    /// <summary>The lines of the program that makes a password hash: it reads the password from its input and writes the hash.</summary>
    public static void WritePasswordHash()
    {
        #region dashboard-password-hash
        var password = Console.ReadLine() ?? throw new InvalidOperationException("Type the password, then press Enter.");
        Console.WriteLine(Bellhop.Dashboard.Security.DashboardPasswordHash.Create(password));
        #endregion
    }

    /// <summary>
    /// Maps the dashboard for Admins, and lets scripts call its JSON API with the keys Admins create on it; the caller
    /// registers Bellhop and authentication.
    /// </summary>
    /// <param name="builder">The application's builder.</param>
    /// <returns>The built application.</returns>
    public static WebApplication BuildWithApiKeys(WebApplicationBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.Services.AddAuthorization();
        var app = builder.Build();

        #region dashboard-api-keys
        app.MapBellhopDashboard("/jobs")
            .RequireRole(DashboardPermission.Operate, "Admins")
            .RequireApiKey();
        #endregion

        return app;
    }

    /// <summary>A script's call to the dashboard's JSON API with its key: the queues, as JSON.</summary>
    /// <param name="http">A client whose base address is the dashboard's JSON API, such as https://app.example/jobs/api/.</param>
    /// <param name="apiKey">The key, read from the script's secret store.</param>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>The queues' JSON.</returns>
    public static async Task<string> ReadQueuesAsync(HttpClient http, string apiKey, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(http);

        #region dashboard-api-key-script
        using var request = new HttpRequestMessage(HttpMethod.Get, "queues");
        request.Headers.Add("Bellhop-Api-Key", apiKey);
        using var response = await http.SendAsync(request, ct);
        response.EnsureSuccessStatusCode();
        var queues = await response.Content.ReadAsStringAsync(ct);
        #endregion

        return queues;
    }
}
