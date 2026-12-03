using Bellhop.Storage.Conformance;

namespace Bellhop.Tests.Storage;

/// <summary>
/// The in-memory store keeps node metrics samples, one per node and time, and removes the old ones on request: it runs
/// the conformance suite's <see cref="NodeSampleConformance"/>.
/// </summary>
[Trait("Req", "TECH-43")]
public sealed class NodeSampleConformanceTests : NodeSampleConformance
{
    protected override Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) => Task.FromResult<ConformanceStore>(new InMemoryConformanceStore());
}
