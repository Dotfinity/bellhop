namespace Bellhop.Dashboard.Security;

/// <summary>A configured user's password hash, read by <see cref="DashboardPasswordHash.TryParse"/>.</summary>
/// <param name="Iterations">The PBKDF2 iteration count.</param>
/// <param name="Salt">The salt, 16 to 64 bytes.</param>
/// <param name="Hash">The derived PBKDF2-HMAC-SHA256 bytes, 32 of them.</param>
internal sealed record StoredPasswordHash(int Iterations, byte[] Salt, byte[] Hash);
