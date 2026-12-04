namespace Bellhop.Dashboard.Security;

/// <summary>What one request was granted, for the endpoint that serves it.</summary>
/// <param name="Permission">View or operate; a request with less is never served.</param>
/// <param name="Principal">
/// The name launches are attributed to: the signed-in user's name, else its name identifier or "sub" claim, else
/// "unnamed"; "anonymous" for an anonymous request to an open Development dashboard; null for an anonymous viewer;
/// "apikey:" and the key's name for a request authenticated by an API key; the configured user's name for a request
/// signed in with basic authentication.
/// </param>
/// <param name="Authenticated">
/// Whether the request carries an authenticated user, an active API key or a basic-authentication user's sign-in.
/// </param>
/// <param name="ReadOnly">Whether the dashboard refuses every operate action.</param>
/// <param name="ByApiKey">
/// Whether an API key authenticated the request, whose scope is then its permission. Such a request never creates or
/// revokes a key, so a leaked key cannot mint more.
/// </param>
/// <param name="ExpiresAt">
/// When the API key that authenticated the request expires, so an event stream opened with it ends then; null for a key
/// that never expires and for a request without a key.
/// </param>
internal sealed record DashboardAccess(
    DashboardPermission Permission, string? Principal, bool Authenticated, bool ReadOnly, bool ByApiKey, DateTimeOffset? ExpiresAt);
