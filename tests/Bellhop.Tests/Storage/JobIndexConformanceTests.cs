using Bellhop.Storage.Conformance;

namespace Bellhop.Tests.Storage;

/// <summary>
/// The in-memory store keeps its secondary index entries once each, pages them in one strict order and compares
/// them exactly: it runs the conformance suite's <see cref="JobIndexConformance"/>.
/// </summary>
[Trait("Req", "TECH-43")]
public sealed class JobIndexConformanceTests : JobIndexConformance
{
    protected override Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) => Task.FromResult<ConformanceStore>(new InMemoryConformanceStore());
}
