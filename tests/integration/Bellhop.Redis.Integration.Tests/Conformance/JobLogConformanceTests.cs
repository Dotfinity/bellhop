using Bellhop.Storage.Conformance;

namespace Bellhop.Redis.Tests.Conformance;

/// <summary>
/// The Redis store keeps a job's captured log in a list beside its hash, first come up to the limit with a mark at the cut, and its progress in the hash: it runs the conformance suite's <see cref="JobLogConformance"/>, each test under a key prefix of its own.
/// </summary>
[Trait("Req", "TECH-105")]
[Trait("Req", "TECH-70")]
[Trait("Req", "REQ-514")]
public sealed class JobLogConformanceTests(RedisServer server) : JobLogConformance
{
    protected override async Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) => await RedisConformanceStore.CreateAsync(server);
}
