namespace Bellhop.PostgreSql.Tests.TestSupport;

/// <summary>
/// A recorded start, at microseconds since the epoch, with the rate limit set at its commit and how many audited starts
/// of the key, its own included, lay in that limit's window then.
/// </summary>
internal sealed record AuditedStart(string Key, long StartedAtUs, int RateLimit, long WindowUs, bool Sliding, long InWindow);
