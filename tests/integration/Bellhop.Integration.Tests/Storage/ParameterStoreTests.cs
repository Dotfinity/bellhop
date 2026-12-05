using Bellhop.Storage.Conformance;

namespace Bellhop.Tests.Storage;

/// <summary>
/// The in-memory store keeps a job's typed parameters as created, replaced by a run's outcome and kept by a
/// requeue: it runs the conformance suite's <see cref="ParameterConformance"/>.
/// </summary>
[Trait("Req", "TECH-43")]
public sealed class ParameterStoreTests : ParameterConformance
{
    protected override Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) => Task.FromResult<ConformanceStore>(new InMemoryConformanceStore());
}
