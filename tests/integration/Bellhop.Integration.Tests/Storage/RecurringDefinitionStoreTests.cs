using Bellhop.Storage.Conformance;

namespace Bellhop.Tests.Storage;

/// <summary>
/// The in-memory store keeps a recurring job's validity window and its configuration origin with its definition, under
/// the conformance suite's <see cref="RecurringDefinitionConformance"/>.
/// </summary>
[Trait("Req", "TECH-43")]
public sealed class RecurringDefinitionStoreTests : RecurringDefinitionConformance
{
    protected override Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) => Task.FromResult<ConformanceStore>(new InMemoryConformanceStore());
}
