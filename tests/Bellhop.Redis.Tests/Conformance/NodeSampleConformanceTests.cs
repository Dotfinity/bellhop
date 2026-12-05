using Bellhop.Storage.Conformance;

namespace Bellhop.Redis.Tests.Conformance;

/// <summary>
/// The Redis store keeps node metrics samples, one per node and time, and removes each old one once however many nodes
/// remove them at once: it runs the conformance suite's <see cref="NodeSampleConformance"/>, each test under a key
/// prefix of its own.
/// </summary>
[Trait("Req", "TECH-105")]
[Trait("Req", "TECH-70")]
public sealed class NodeSampleConformanceTests(RedisServer server) : NodeSampleConformance
{
    protected override async Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) => await RedisConformanceStore.CreateAsync(server);
}
