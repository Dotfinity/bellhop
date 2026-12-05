using Bellhop.Storage.Conformance;

namespace Bellhop.Redis.Tests.Conformance;

/// <summary>
/// Claiming one given job on the Redis store, which Inline execution does for the job its enqueue just created: it runs the conformance suite's <see cref="ClaimByIdConformance"/>, each test under a key prefix of its own.
/// </summary>
[Trait("Req", "TECH-105")]
[Trait("Req", "TECH-70")]
public sealed class ClaimByIdConformanceTests(RedisServer server) : ClaimByIdConformance
{
    protected override async Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) => await RedisConformanceStore.CreateAsync(server);
}
