using Bellhop.Storage.Conformance;

namespace Bellhop.Redis.Tests.Conformance;

/// <summary>
/// The Redis store reads the jobs list newest first from its sequence-scored index sets, a bounded read of one set at a time, checking the other criteria on each job: it runs the conformance suite's <see cref="QueryJobsConformance"/>, each test under a key prefix of its own.
/// </summary>
[Trait("Req", "TECH-105")]
[Trait("Req", "TECH-70")]
[Trait("Req", "TECH-66")]
public sealed class QueryJobsConformanceTests(RedisServer server) : QueryJobsConformance
{
    protected override async Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) => await RedisConformanceStore.CreateAsync(server);
}
