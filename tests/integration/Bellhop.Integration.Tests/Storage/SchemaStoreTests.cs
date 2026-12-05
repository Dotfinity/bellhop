using Bellhop.Storage.Conformance;

namespace Bellhop.Tests.Storage;

/// <summary>
/// The in-memory store reports its schema at the version it expects, migrates it again to no effect, and reports
/// the same capabilities every time: it runs the conformance suite's <see cref="SchemaConformance"/>.
/// </summary>
[Trait("Req", "TECH-43")]
public sealed class SchemaStoreTests : SchemaConformance
{
    protected override Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) => Task.FromResult<ConformanceStore>(new InMemoryConformanceStore());
}
