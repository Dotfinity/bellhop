using Microsoft.AspNetCore.Builder;

namespace Bellhop.Dashboard;

/// <summary>
/// Configures every endpoint of a mapped Bellhop dashboard: its pages, its JSON API and its assets. RequireAuthorization,
/// AllowAnonymous, RequireHost and the other endpoint conventions work on it as on any endpoint.
/// </summary>
/// <remarks>
/// Outside Development the host does not start unless the dashboard has an authorization requirement or
/// AllowAnonymous() was called. A signed-in request that passes the requirement has operate permission, unless
/// <see cref="RequirePermissionPolicies"/> grants view and operate by separate policies; a request that is not signed
/// in gets no more than anonymous requests do, even where the requirement lets it through. The host's fallback
/// authorization policy protects a dashboard with no requirement of its own, but grants view only. AllowAnonymous() lets
/// anonymous requests view the dashboard, never operate; in Development a dashboard with no requirement is open to
/// anonymous requests with operate permission. Configure the dashboard before the host starts.
/// </remarks>
public sealed class BellhopDashboardConventionBuilder : IEndpointConventionBuilder
{
    internal BellhopDashboardConventionBuilder(MappedDashboard dashboard)
    {
        Dashboard = dashboard;
    }

    internal MappedDashboard Dashboard { get; }

    /// <inheritdoc/>
    public void Add(Action<EndpointBuilder> convention)
    {
        ArgumentNullException.ThrowIfNull(convention);
        Dashboard.Endpoints.AddConvention(convention);
    }

    /// <inheritdoc/>
    public void Finally(Action<EndpointBuilder> finallyConvention)
    {
        ArgumentNullException.ThrowIfNull(finallyConvention);
        Dashboard.Endpoints.AddFinallyConvention(finallyConvention);
    }

    /// <summary>Refuses every operate action, whatever the caller's permissions; pages and reads are served as before.</summary>
    /// <returns>This builder.</returns>
    public BellhopDashboardConventionBuilder ReadOnly()
    {
        Dashboard.SetReadOnly();
        return this;
    }

    /// <summary>
    /// Grants view and operate by separate authorization policies: a principal that satisfies the operate policy has
    /// operate, which includes view; one that satisfies only the view policy has view; one that satisfies neither is
    /// refused with 403. It also requires an authenticated user, as RequireAuthorization() does, so an anonymous
    /// request gets the authentication scheme's challenge.
    /// </summary>
    /// <param name="viewPolicy">The name of the policy that grants view.</param>
    /// <param name="operatePolicy">The name of the policy that grants operate.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="InvalidOperationException">The policies were already set. A policy that is not registered fails the host's start.</exception>
    public BellhopDashboardConventionBuilder RequirePermissionPolicies(string viewPolicy, string operatePolicy)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(viewPolicy);
        ArgumentException.ThrowIfNullOrWhiteSpace(operatePolicy);
        Dashboard.SetPolicies(new PermissionPolicies(viewPolicy, operatePolicy));
        return this.RequireAuthorization();
    }
}
