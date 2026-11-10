namespace Bellhop.Dashboard;

/// <summary>The permission a dashboard endpoint needs: view for pages and reads, operate for actions.</summary>
internal sealed record DashboardEndpointNeeds(DashboardPermission Permission);
