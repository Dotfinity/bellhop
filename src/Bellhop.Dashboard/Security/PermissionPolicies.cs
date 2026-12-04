namespace Bellhop.Dashboard.Security;

/// <summary>The view and operate policies given to RequirePermissionPolicies.</summary>
internal sealed record PermissionPolicies(string View, string Operate);
