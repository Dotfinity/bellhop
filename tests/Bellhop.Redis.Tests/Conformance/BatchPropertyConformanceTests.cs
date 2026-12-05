using Bellhop.Storage.Conformance;

namespace Bellhop.Redis.Tests.Conformance;

/// <summary>
/// Random runs of batches mixed with every way a job's state changes on the Redis store, under the conformance suite's
/// <see cref="BatchPropertyConformance"/>, each run under a key prefix of its own.
/// </summary>
[Trait("Req", "TECH-105")]
[Trait("Req", "TECH-70")]
public sealed class BatchPropertyConformanceTests(RedisServer server) : BatchPropertyConformance
{
    // Each step reads every job back through the keys under the prefix, so it runs fewer random runs than the suite asks.
    protected override int RandomRuns => 3;

    protected override async Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) => await RedisConformanceStore.CreateAsync(server);
}
