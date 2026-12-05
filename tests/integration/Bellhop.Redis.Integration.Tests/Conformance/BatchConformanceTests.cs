using Bellhop.Storage.Conformance;

namespace Bellhop.Redis.Tests.Conformance;

/// <summary>
/// The Redis store keeps batches in a hash that counts their members by kind of state, moved in the script that moves a
/// member, and removes finished batches with their members: it runs the conformance suite's <see cref="BatchConformance"/>,
/// each test under a key prefix of its own.
/// </summary>
[Trait("Req", "TECH-105")]
[Trait("Req", "TECH-70")]
[Trait("Req", "TECH-67")]
public sealed class BatchConformanceTests(RedisServer server) : BatchConformance
{
    protected override async Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) => await RedisConformanceStore.CreateAsync(server);
}
