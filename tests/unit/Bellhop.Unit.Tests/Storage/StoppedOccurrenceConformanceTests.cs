using Bellhop.Storage.Conformance;
using Bellhop.Storage.Conformance.Recurring;

namespace Bellhop.Tests.Storage;

/// <summary>
/// The in-memory store skips a recurring job's waiting occurrences in the write that pauses, orphans or removes it, and
/// in no other: it runs the conformance suite's <see cref="StoppedOccurrenceConformance"/>.
/// </summary>
[Trait("Req", "TECH-43")]
public sealed class StoppedOccurrenceConformanceTests : StoppedOccurrenceConformance
{
    // The calls take microseconds, so more rounds meet the rarer interleavings.
    protected override int RaceRounds => 200;

    protected override Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) => Task.FromResult<ConformanceStore>(new InMemoryConformanceStore());
}
