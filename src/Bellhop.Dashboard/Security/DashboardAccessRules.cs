namespace Bellhop.Dashboard.Security;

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
        // The dashboard's own sign-in is the requirement, so neither the host's fallback policy nor Development opens it.
        if (settings.BasicAuth is not null)
        {
            var anonymous = endpoint.AllowAnonymous ? DashboardPermission.View : DashboardPermission.None;
            return new DashboardAccessRules(HasRequirement: true, UsesFallbackPolicy: false, anonymous, Refused: false);
        }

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
        if (settings.BasicAuth is { } basicAuth)
        {
            parts.Add(basicAuth.Describe());
            if (AnonymousGrant == DashboardPermission.View)
            {
                parts.Add("anonymous requests can view");
            }
        }
        else if (!HasRequirement)
        {
            parts.Add(AnonymousGrant == DashboardPermission.Operate
                ? "open in Development: anonymous requests have operate at a loopback host name"
                : "no authorization requirement: anonymous requests can view");
        }
        else
        {
            parts.Add(UsesFallbackPolicy ? "authorization required by the fallback policy: requests that pass it can view" : "authorization required");
            if (settings.Policies is { } policies)
            {
                parts.Add($"view policy {policies.View}, operate policy {policies.Operate}");
            }

            parts.AddRange(settings.Grants.Select(g => $"{g.Level.ToText()} by {g.Holder}"));

            if (AnonymousGrant == DashboardPermission.View)
            {
                parts.Add("anonymous requests can view");
            }
        }

        if (settings.ApiKeys)
        {
            parts.Add("API keys accepted");
        }

        if (settings.ReadOnly)
        {
            parts.Add("read-only");
        }

        return string.Join("; ", parts);
    }
}
