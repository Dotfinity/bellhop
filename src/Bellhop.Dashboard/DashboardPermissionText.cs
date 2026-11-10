namespace Bellhop.Dashboard;

internal static class DashboardPermissionText
{
    public static string ToText(this DashboardPermission permission) => permission switch
    {
        DashboardPermission.Operate => "operate",
        DashboardPermission.View => "view",
        _ => "none",
    };
}
