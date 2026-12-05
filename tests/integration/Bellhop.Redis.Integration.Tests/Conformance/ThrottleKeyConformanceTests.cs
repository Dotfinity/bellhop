using Bellhop.Storage.Conformance;

namespace Bellhop.Redis.Tests.Conformance;

/// <summary>
/// The Redis store reads the throttle keys with their settings, holders and waiting jobs: it runs the conformance suite's <see cref="ThrottleKeyConformance"/>, each test under a key prefix of
/// its own.
/// </summary>
[Trait("Req", "TECH-105")]
[Trait("Req", "TECH-70")]
public sealed class ThrottleKeyConformanceTests(RedisServer server) : ThrottleKeyConformance
{
    protected override async Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) => await RedisConformanceStore.CreateAsync(server);
}
