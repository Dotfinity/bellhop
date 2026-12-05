using Bellhop.Storage.Conformance;

namespace Bellhop.Redis.Tests.Conformance;

/// <summary>
/// The Redis store keeps a recurring job's validity window and its configuration origin in the job's definition hash:
/// it runs the conformance suite's <see cref="RecurringDefinitionConformance"/>, each test under a key prefix of its own.
/// </summary>
[Trait("Req", "TECH-105")]
[Trait("Req", "TECH-70")]
public sealed class RecurringDefinitionConformanceTests(RedisServer server) : RecurringDefinitionConformance
{
    protected override async Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) => await RedisConformanceStore.CreateAsync(server);
}
