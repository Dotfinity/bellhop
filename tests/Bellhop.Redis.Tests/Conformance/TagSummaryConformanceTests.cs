using Bellhop.Storage.Conformance;

namespace Bellhop.Redis.Tests.Conformance;

/// <summary>
/// The Redis store reads the tags in use with their counts, by the store's own cursor: it runs the conformance suite's <see cref="TagSummaryConformance"/>, each test under a key prefix of
/// its own.
/// </summary>
[Trait("Req", "TECH-105")]
[Trait("Req", "TECH-70")]
public sealed class TagSummaryConformanceTests(RedisServer server) : TagSummaryConformance
{
    protected override async Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) => await RedisConformanceStore.CreateAsync(server);
}
