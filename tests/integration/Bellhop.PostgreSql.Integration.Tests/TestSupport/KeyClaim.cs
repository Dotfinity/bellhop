namespace Bellhop.PostgreSql.Tests.TestSupport;

/// <summary>A claim of a job with a concurrency key: how many jobs with it were processing at its commit, its own included, and the key's Max then.</summary>
internal sealed record KeyClaim(long JobId, string Key, long Holders, int Max);
