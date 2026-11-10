using Microsoft.AspNetCore.Authorization;

namespace Bellhop.Dashboard;

/// <summary>How one dashboard endpoint is protected, read from its metadata once its conventions have run.</summary>
/// <param name="HasRequirement">RequireAuthorization, or another authorization requirement, is on the endpoint.</param>
/// <param name="AllowAnonymous">AllowAnonymous() is on the endpoint.</param>
internal sealed record EndpointProtection(bool HasRequirement, bool AllowAnonymous)
{
    public static EndpointProtection From(IEnumerable<object> metadata) => new(
        metadata.Any(m => m is IAuthorizeData or AuthorizationPolicy or IAuthorizationRequirementData),
        metadata.Any(m => m is IAllowAnonymous));
}

/// <summary>The view and operate policies given to RequirePermissionPolicies.</summary>
internal sealed record PermissionPolicies(string View, string Operate);

/// <summary>What the node's start decided about the whole dashboard; fixed once the dashboard is open.</summary>
/// <param name="IsDevelopment">The host's environment is Development.</param>
/// <param name="HasFallbackPolicy">The host has a fallback authorization policy, which protects endpoints with no requirement.</param>
/// <param name="ReadOnly">ReadOnly() was called.</param>
/// <param name="Policies">The separate view and operate policies, or null when passing the requirement gives operate.</param>
internal sealed record DashboardSettings(bool IsDevelopment, bool HasFallbackPolicy, bool ReadOnly, PermissionPolicies? Policies);

/// <summary>Who may use one dashboard endpoint: the access rules every page and JSON API call is judged by.</summary>
/// <param name="HasRequirement">
/// A request must pass an authorization requirement for more than the anonymous grant: the endpoint's own, or the
/// host's fallback policy where the endpoint has none and does not allow anonymous requests.
/// </param>
/// <param name="UsesFallbackPolicy">The requirement is the host's fallback policy, which grants view, never operate.</param>
/// <param name="AnonymousGrant">What every request has, signed in or not.</param>
/// <param name="Refused">The endpoint is open to anonymous requests outside Development without AllowAnonymous().</param>
internal sealed record DashboardAccessRules(bool HasRequirement, bool UsesFallbackPolicy, DashboardPermission AnonymousGrant, bool Refused)
{
    public static DashboardAccessRules For(EndpointProtection endpoint, DashboardSettings settings)
    {
        // The fallback policy applies to an endpoint with no authorization metadata at all, which AllowAnonymous is.
        var usesFallback = !endpoint.HasRequirement && !endpoint.AllowAnonymous && settings.HasFallbackPolicy;
        var hasRequirement = endpoint.HasRequirement || usesFallback;

        var grant = DashboardPermission.None;
        if (!hasRequirement && settings.IsDevelopment)
        {
            grant = DashboardPermission.Operate;
        }
        else if (endpoint.AllowAnonymous)
        {
            // Never operate: outside an open Development dashboard, operate needs an authenticated principal that passed a requirement.
            grant = DashboardPermission.View;
        }

        var refused = !hasRequirement && !settings.IsDevelopment && !endpoint.AllowAnonymous;
        return new DashboardAccessRules(hasRequirement, usesFallback, grant, refused);
    }

    /// <summary>How the startup summary describes these rules.</summary>
    public string Describe(DashboardSettings settings)
    {
        var parts = new List<string>();
        if (!HasRequirement)
        {
            parts.Add(AnonymousGrant == DashboardPermission.Operate
                ? "open in Development: anonymous requests have operate"
                : "no authorization requirement: anonymous requests can view");
        }
        else
        {
            parts.Add(UsesFallbackPolicy ? "authorization required by the fallback policy: requests that pass it can view" : "authorization required");
            if (settings.Policies is { } policies)
            {
                parts.Add($"view policy {policies.View}, operate policy {policies.Operate}");
            }

            if (AnonymousGrant == DashboardPermission.View)
            {
                parts.Add("anonymous requests can view");
            }
        }

        if (settings.ReadOnly)
        {
            parts.Add("read-only");
        }

        return string.Join("; ", parts);
    }
}
