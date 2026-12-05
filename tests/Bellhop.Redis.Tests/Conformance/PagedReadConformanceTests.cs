using Bellhop.Storage.Conformance;

namespace Bellhop.Redis.Tests.Conformance;

/// <summary>
/// The Redis store pages its nodes, recurring jobs, API keys and queues: it runs the conformance suite's <see cref="PagedReadConformance"/>, each test under a key prefix of
/// its own.
/// </summary>
[Trait("Req", "TECH-105")]
[Trait("Req", "TECH-70")]
public sealed class PagedReadConformanceTests(RedisServer server) : PagedReadConformance
{
    protected override async Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) => await RedisConformanceStore.CreateAsync(server);
}
