namespace Bellhop.Dashboard;

/// <summary>What a request may do on the dashboard. Ordered: operate includes view.</summary>
internal enum DashboardPermission
{
    None = 0,
    View = 1,
    Operate = 2,
}

/// <summary>What one request was granted, for the endpoint that serves it.</summary>
/// <param name="Permission">View or operate; a request with less is never served.</param>
/// <param name="Principal">The name launches are attributed to: the user's, "anonymous" for an open Development dashboard, or null.</param>
/// <param name="Authenticated">Whether the request carries an authenticated user.</param>
/// <param name="ReadOnly">Whether the dashboard refuses every operate action.</param>
internal sealed record DashboardAccess(DashboardPermission Permission, string? Principal, bool Authenticated, bool ReadOnly);

internal static class DashboardPermissionText
{
    public static string ToText(this DashboardPermission permission) => permission switch
    {
        DashboardPermission.Operate => "operate",
        DashboardPermission.View => "view",
        _ => "none",
    };
}
