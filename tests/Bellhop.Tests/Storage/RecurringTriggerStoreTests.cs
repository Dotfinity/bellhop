using Bellhop.Storage.Conformance;

namespace Bellhop.Tests.Storage;

/// <summary>
/// The in-memory store lands one trigger per due instant however many nodes trigger it, through its compare-and-set,
/// and starts each waiting occurrence and removes each expired miss record once: it runs the conformance suite's
/// <see cref="RecurringTriggerConformance"/>.
/// </summary>
[Trait("Req", "TECH-43")]
public sealed class RecurringTriggerStoreTests : RecurringTriggerConformance
{
    protected override Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) => Task.FromResult<ConformanceStore>(new InMemoryConformanceStore());
}
