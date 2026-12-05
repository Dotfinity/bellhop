using Bellhop.Storage.Conformance;

namespace Bellhop.Redis.Tests.Conformance;

/// <summary>
/// The Redis store lands one trigger per due instant however many nodes trigger it, through the compare-and-set of its
/// write-recurring script, which also reads the maintenance pause, and starts each waiting occurrence and removes each
/// expired miss record once: it runs the conformance suite's <see cref="RecurringTriggerConformance"/>, each test under a
/// key prefix of its own.
/// </summary>
[Trait("Req", "TECH-105")]
[Trait("Req", "TECH-70")]
[Trait("Req", "TECH-57")]
[Trait("Req", "TECH-45")]
public sealed class RecurringTriggerConformanceTests(RedisServer server) : RecurringTriggerConformance
{
    protected override async Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) => await RedisConformanceStore.CreateAsync(server);
}
