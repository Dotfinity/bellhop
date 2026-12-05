using Bellhop.Storage.Conformance;

namespace Bellhop.Tests.Storage;

/// <summary>
/// The in-memory store promotes each due job once however many nodes promote at once, and reports how soon the next one
/// falls due within the look-ahead: it runs the conformance suite's <see cref="PromotionConformance"/>.
/// </summary>
[Trait("Req", "TECH-43")]
public sealed class PromotionConformanceTests : PromotionConformance
{
    protected override Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) => Task.FromResult<ConformanceStore>(new InMemoryConformanceStore());
}
