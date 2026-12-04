using System.Diagnostics.CodeAnalysis;
using Bellhop.Dashboard.Endpoints;
using Bellhop.Dashboard.Security;
using Bellhop.Hosting;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

#pragma warning disable IDE0130 // In the namespace it extends, so MapBellhopDashboard needs no using.
namespace Microsoft.AspNetCore.Builder;

/// <summary>Maps the Bellhop dashboard on ASP.NET Core endpoint routing.</summary>
public static class BellhopDashboardEndpointRouteBuilderExtensions
{
    /// <summary>
    /// Maps the Bellhop dashboard and its JSON API under <paramref name="pattern"/>. The dashboard reads the store
    /// configured with AddBellhop, so it works on any node, with or without the client or the worker.
    /// </summary>
    /// <remarks>
    /// Map it on the application itself, before the host starts: the node checks who may use the dashboard while it
    /// starts. Outside Development the start fails unless the dashboard has an authorization requirement, such as
    /// <c>.RequireAuthorization("Admins")</c> or <c>.RequireBasicAuth()</c>, or <c>.AllowAnonymous()</c> was called to let
    /// anonymous requests view it.
    /// Its endpoints are left out of the host's API explorer and OpenAPI documents; the JSON API has its own, at
    /// <c>{pattern}/api/openapi.json</c>.
    /// </remarks>
    /// <param name="endpoints">The application's endpoints.</param>
    /// <param name="pattern">The dashboard's path, such as <c>/jobs</c>: a literal path starting with a slash.</param>
    /// <returns>A builder that configures every dashboard endpoint.</returns>
    /// <exception cref="ArgumentException">The pattern is blank, does not start with a slash, or has route parameters.</exception>
    /// <exception cref="InvalidOperationException">
    /// AddBellhop was not called, the endpoints are a route group, or the Bellhop node has already started.
    /// </exception>
    public static BellhopDashboardConventionBuilder MapBellhopDashboard(this IEndpointRouteBuilder endpoints, [StringSyntax("Route")] string pattern)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        var path = DashboardPath.Normalize(pattern);

        // A group's conventions apply only when its own endpoints are built, after the node has checked the
        // dashboard, so the node would judge the dashboard by less than the host serves.
        if (endpoints is RouteGroupBuilder)
        {
            throw new InvalidOperationException(
                $"MapBellhopDashboard(\"{pattern}\") was called on a route group. Map the dashboard on the application, " +
                "with the group's path in its pattern, and put the conventions on the dashboard: " +
                "app.MapBellhopDashboard(\"/admin/jobs\").RequireAuthorization(...).");
        }

        var registration = endpoints.ServiceProvider.GetService<BellhopRegistration>() ?? throw new InvalidOperationException(
            "MapBellhopDashboard needs Bellhop: call builder.Services.AddBellhop(...) before the application is built, " +
            "and configure the store the dashboard reads there.");

        // One cap on password checks for the host, whatever the number of dashboards: a static would be shared by every
        // Bellhop instance in the process, so the host's registration carries it, through its first dashboard.
        var checkSlots = registration.MappedDashboards().OfType<MappedDashboard>().FirstOrDefault()?.CheckSlots
            ?? new PasswordCheckSlots(Environment.ProcessorCount, PasswordCheckSlots.DefaultWait);
        var dashboard = new MappedDashboard(path, endpoints.ServiceProvider, checkSlots);
        DashboardApi.Map(dashboard);
        registration.AddDashboard(dashboard);
        endpoints.DataSources.Add(dashboard.Endpoints);
        return new BellhopDashboardConventionBuilder(dashboard);
    }
}
