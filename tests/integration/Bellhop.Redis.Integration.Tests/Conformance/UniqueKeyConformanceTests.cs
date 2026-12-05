using Bellhop.Storage.Conformance;

namespace Bellhop.Redis.Tests.Conformance;

/// <summary>
/// The Redis store keeps one active job per unique key however many nodes create, reschedule or requeue with it at once: it runs the conformance suite's <see cref="UniqueKeyConformance"/>, each test under a key prefix of its own.
/// </summary>
[Trait("Req", "TECH-105")]
[Trait("Req", "TECH-70")]
public sealed class UniqueKeyConformanceTests(RedisServer server) : UniqueKeyConformance
{
    protected override async Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) => await RedisConformanceStore.CreateAsync(server);
}
