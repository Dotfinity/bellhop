using Microsoft.AspNetCore.Authorization;

namespace Bellhop.Dashboard.Security;

/// <summary>A level given by RequireRole or RequireClaim to the principals its policy accepts.</summary>
/// <param name="Level">View or operate.</param>
/// <param name="Holder">Who has it, for the startup summary and warning: "role Support or Admins", say.</param>
/// <param name="Policy">
/// ASP.NET Core's own role or claim requirement, so a role or claim matches here exactly as it does on the host's other
/// endpoints. It names no authentication scheme, so it judges the principal the dashboard's requirement produced.
/// </param>
internal sealed record DashboardGrant(DashboardPermission Level, string Holder, AuthorizationPolicy Policy)
{
    public static DashboardGrant ForRoles(DashboardPermission level, IReadOnlyList<string> roles) =>
        new(level, $"role {string.Join(" or ", roles)}", new AuthorizationPolicyBuilder().RequireRole(roles).Build());

    public static DashboardGrant ForClaim(DashboardPermission level, string claimType, IReadOnlyList<string> allowedValues) =>
        new(
            level,
            allowedValues.Count == 0 ? $"claim {claimType}" : $"claim {claimType} with the value {string.Join(" or ", allowedValues)}",
            new AuthorizationPolicyBuilder().RequireClaim(claimType, allowedValues).Build());
}
