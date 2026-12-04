namespace Bellhop.Dashboard.Security;

/// <summary>A password that a configured user signed in with, kept only as a keyed digest, and when it was verified.</summary>
/// <param name="Digest">The HMAC-SHA256 of the password under the dashboard's own random key.</param>
/// <param name="VerifiedAt">When PBKDF2 verified it.</param>
internal sealed record BasicAuthVerification(byte[] Digest, DateTimeOffset VerifiedAt);
