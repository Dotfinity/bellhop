using Bellhop.Dashboard.Security;

namespace Bellhop.Dashboard.Endpoints;

/// <summary>The permission a dashboard endpoint needs: view for pages and reads, operate for actions.</summary>
internal sealed record DashboardEndpointNeeds(DashboardPermission Permission);
