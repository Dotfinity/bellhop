namespace Bellhop.Dashboard;

/// <summary>What one request was granted, for the endpoint that serves it.</summary>
/// <param name="Permission">View or operate; a request with less is never served.</param>
/// <param name="Principal">
/// The name launches are attributed to: the signed-in user's name, else its name identifier or "sub" claim, else
/// "unnamed"; "anonymous" for an anonymous request to an open Development dashboard; null for an anonymous viewer.
/// </param>
/// <param name="Authenticated">Whether the request carries an authenticated user.</param>
/// <param name="ReadOnly">Whether the dashboard refuses every operate action.</param>
internal sealed record DashboardAccess(DashboardPermission Permission, string? Principal, bool Authenticated, bool ReadOnly);
