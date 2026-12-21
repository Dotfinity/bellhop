using Bellhop.Storage.Conformance;
using Bellhop.Storage.Conformance.Recurring;

namespace Bellhop.Tests.Storage;

/// <summary>
/// The in-memory store decides each occurrence of a recurring job against the earlier ones of its name, and starts the
/// waiting ones in turn: it runs the conformance suite's <see cref="OccurrenceConformance"/>.
/// </summary>
[Trait("Req", "TECH-43")]
public sealed class OccurrenceConformanceTests : OccurrenceConformance
{
    protected override Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) => Task.FromResult<ConformanceStore>(new InMemoryConformanceStore());
}
