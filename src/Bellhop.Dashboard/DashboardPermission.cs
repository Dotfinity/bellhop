namespace Bellhop.Dashboard;

/// <summary>What a request may do on the dashboard. Ordered: operate includes view.</summary>
internal enum DashboardPermission
{
    None = 0,
    View = 1,
    Operate = 2,
}
