using System.Runtime.CompilerServices;
using Microsoft.AspNetCore.Builder;

namespace Bellhop.Dashboard;

/// <summary>
/// Configures every endpoint of a mapped Bellhop dashboard: its pages, its JSON API and its assets. RequireAuthorization,
/// AllowAnonymous, RequireHost and the other endpoint conventions work on it as on any endpoint.
/// </summary>
/// <remarks>
/// Outside Development the host does not start unless the dashboard has an authorization requirement or
/// AllowAnonymous() was called. A signed-in request that passes the requirement has operate permission, unless
/// <see cref="RequirePermissionPolicies"/>, <see cref="RequireRole"/> or <see cref="RequireClaim(DashboardPermission, string, string[])"/> grant the levels:
/// then the request has the highest level any of them gives it, and none (403) where none does. The requirement, with
/// any RequireAuthorization policies, must still pass, as on any endpoint. A request that is not signed in gets no more
/// than anonymous requests do, even where the requirement lets it through. The host's fallback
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

    /// <summary>
    /// Grants <paramref name="permission"/> to signed-in principals in any of <paramref name="roles"/>, matched as
    /// ASP.NET Core's RequireRole matches them: each role whole and case-sensitive. Call it once per level, or more.
    /// Unlike the calls on an authorization policy, the calls add up: a principal needs any one of the roles and claims
    /// they name, not all of them, and has the highest level among those it holds (operate includes view). A rule that
    /// needs a role and a claim together is a policy, given to <see cref="RequirePermissionPolicies"/>. A signed-in
    /// principal with none of them is refused with 403, or has what anonymous requests have where AllowAnonymous() was
    /// called. It also requires an authenticated user, as RequireAuthorization() does, so an anonymous request gets the
    /// authentication scheme's challenge. Next to RequireAuthorization(policy), every request must still pass that
    /// policy, which then grants no level of its own: a dashboard whose grants give only view lets nobody operate.
    /// </summary>
    /// <example><c>.RequireRole(DashboardPermission.View, "Support").RequireRole(DashboardPermission.Operate, "Admins")</c></example>
    /// <param name="permission">View or operate.</param>
    /// <param name="roles">The roles that have it; at least one.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="permission"/> is not view or operate.</exception>
    /// <exception cref="ArgumentException"><paramref name="roles"/> is empty, or one of them is null or blank.</exception>
    public BellhopDashboardConventionBuilder RequireRole(DashboardPermission permission, params string[] roles)
    {
        ThrowIfNotALevel(permission);
        string[] copy = [.. ThrowIfEmpty(roles, "Give at least one role.")];
        ThrowIfAnyBlank(copy, nameof(roles));
        Dashboard.AddGrant(DashboardGrant.ForRoles(permission, copy));
        return this.RequireAuthorization();
    }

    /// <summary>
    /// Grants <paramref name="permission"/> to signed-in principals with a claim of <paramref name="claimType"/>, of any
    /// value. The type matches in any case, as ASP.NET Core's RequireClaim matches it. The grants of every RequireClaim
    /// and RequireRole call add up, as <see cref="RequireRole"/> describes.
    /// </summary>
    /// <param name="permission">View or operate.</param>
    /// <param name="claimType">The claim's type.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="permission"/> is not view or operate.</exception>
    /// <exception cref="ArgumentException"><paramref name="claimType"/> is null or blank.</exception>
    public BellhopDashboardConventionBuilder RequireClaim(DashboardPermission permission, string claimType)
    {
        ThrowIfNotALevel(permission);
        ArgumentException.ThrowIfNullOrWhiteSpace(claimType);
        Dashboard.AddGrant(DashboardGrant.ForClaim(permission, claimType, []));
        return this.RequireAuthorization();
    }

    /// <summary>
    /// Grants <paramref name="permission"/> to signed-in principals with a claim of <paramref name="claimType"/> whose
    /// value is one of <paramref name="allowedValues"/>, matched as ASP.NET Core's RequireClaim matches them: the type in
    /// any case, the value case-sensitive. The grants of every RequireClaim and RequireRole call add up, as
    /// <see cref="RequireRole"/> describes.
    /// </summary>
    /// <example><c>.RequireClaim(DashboardPermission.Operate, "scope", "jobs.operate")</c></example>
    /// <param name="permission">View or operate.</param>
    /// <param name="claimType">The claim's type.</param>
    /// <param name="allowedValues">
    /// The values that grant it; at least one. An empty list, such as a configuration section that is missing, throws
    /// rather than granting the level to any value; the overload without values does that.
    /// </param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="permission"/> is not view or operate.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="claimType"/> is null or blank, or <paramref name="allowedValues"/> is empty or has a null or blank value.
    /// </exception>
    public BellhopDashboardConventionBuilder RequireClaim(DashboardPermission permission, string claimType, params string[] allowedValues)
    {
        ThrowIfNotALevel(permission);
        ArgumentException.ThrowIfNullOrWhiteSpace(claimType);
        string[] copy = [.. ThrowIfEmpty(allowedValues, "Give at least one value, or call RequireClaim(permission, claimType) to accept any value.")];
        ThrowIfAnyBlank(copy, nameof(allowedValues));
        Dashboard.AddGrant(DashboardGrant.ForClaim(permission, claimType, copy));
        return this.RequireAuthorization();
    }

    private static void ThrowIfNotALevel(DashboardPermission permission)
    {
        if (permission is not (DashboardPermission.View or DashboardPermission.Operate))
        {
            throw new ArgumentOutOfRangeException(nameof(permission), permission, "Grant view or operate.");
        }
    }

    private static string[] ThrowIfEmpty(string[] values, string message, [CallerArgumentExpression(nameof(values))] string? paramName = null)
    {
        ArgumentNullException.ThrowIfNull(values, paramName);
        return values.Length == 0 ? throw new ArgumentException(message, paramName) : values;
    }

    private static void ThrowIfAnyBlank(string[] values, string paramName)
    {
        if (values.Any(string.IsNullOrWhiteSpace))
        {
            throw new ArgumentException("A null or blank value matches no principal; remove it.", paramName);
        }
    }
}
