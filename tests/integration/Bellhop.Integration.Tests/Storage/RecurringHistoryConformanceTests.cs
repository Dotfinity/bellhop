using Bellhop.Storage.Conformance;

namespace Bellhop.Tests.Storage;

/// <summary>
/// The in-memory store reads a recurring job's latest occurrences, newest first, with their jobs' state and latest
/// attempt: it runs the conformance suite's <see cref="RecurringHistoryConformance"/>.
/// </summary>
[Trait("Req", "TECH-43")]
public sealed class RecurringHistoryConformanceTests : RecurringHistoryConformance
{
    protected override Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) => Task.FromResult<ConformanceStore>(new InMemoryConformanceStore());
}
