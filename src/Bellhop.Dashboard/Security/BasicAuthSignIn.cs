namespace Bellhop.Dashboard.Security;

/// <summary>What one request's Basic credentials signed it in as.</summary>
/// <param name="User">The configured user it signed in as; null where it did not sign in.</param>
/// <param name="Presented">Whether the request sent Basic credentials at all, readable or not.</param>
/// <param name="Refusal">
/// Why it did not sign in, for the Debug log, naming no password and no name that is not a user's; empty when it did.
/// </param>
internal sealed record BasicAuthSignIn(ConfiguredBasicAuthUser? User, bool Presented, string Refusal);
