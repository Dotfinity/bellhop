using Bellhop.Storage.Conformance;

namespace Bellhop.Tests.Storage;

/// <summary>
/// The in-memory store's job results, under the conformance suite's <see cref="ResultConformance"/>.
/// </summary>
[Trait("Req", "TECH-43")]
public sealed class ResultStoreTests : ResultConformance
{
    protected override Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) => Task.FromResult<ConformanceStore>(new InMemoryConformanceStore());
}
