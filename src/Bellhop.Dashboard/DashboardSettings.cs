namespace Bellhop.Dashboard;

/// <summary>What the node's start decided about the whole dashboard; fixed once the dashboard is open.</summary>
/// <param name="IsDevelopment">The host's environment is Development.</param>
/// <param name="HasFallbackPolicy">The host has a fallback authorization policy, which protects endpoints with no requirement.</param>
/// <param name="ReadOnly">ReadOnly() was called.</param>
/// <param name="Policies">The separate view and operate policies, or null when passing the requirement gives operate.</param>
internal sealed record DashboardSettings(bool IsDevelopment, bool HasFallbackPolicy, bool ReadOnly, PermissionPolicies? Policies);
