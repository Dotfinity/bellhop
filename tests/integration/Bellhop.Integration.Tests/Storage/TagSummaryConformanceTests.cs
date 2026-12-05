using Bellhop.Storage.Conformance;

namespace Bellhop.Tests.Storage;

/// <summary>
/// The in-memory store reads the tags in use with their counts, by the store's own cursor: it runs the conformance suite's <see cref="TagSummaryConformance"/>.
/// </summary>
[Trait("Req", "TECH-43")]
public sealed class TagSummaryConformanceTests : TagSummaryConformance
{
    protected override Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) => Task.FromResult<ConformanceStore>(new InMemoryConformanceStore());
}
