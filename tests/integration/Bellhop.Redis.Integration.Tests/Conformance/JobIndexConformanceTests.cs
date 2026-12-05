using Bellhop.Storage.Conformance;

namespace Bellhop.Redis.Tests.Conformance;

/// <summary>
/// The Redis store keeps its secondary index entries once each in a sorted set per index and value, pages them in one strict order and compares them exactly: it runs the conformance suite's <see cref="JobIndexConformance"/>, each test under a key prefix of its own.
/// </summary>
[Trait("Req", "TECH-105")]
[Trait("Req", "TECH-70")]
[Trait("Req", "TECH-37")]
public sealed class JobIndexConformanceTests(RedisServer server) : JobIndexConformance
{
    protected override async Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) => await RedisConformanceStore.CreateAsync(server);
}
