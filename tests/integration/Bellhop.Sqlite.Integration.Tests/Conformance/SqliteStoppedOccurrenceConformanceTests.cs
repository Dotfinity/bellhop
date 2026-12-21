using Bellhop.Storage.Conformance;

namespace Bellhop.Sqlite.Tests.Conformance;

/// <summary>
/// The SQLite store skips a recurring job's waiting occurrences in the write that pauses, orphans or removes it, and in
/// no other: it runs the conformance suite's <see cref="StoppedOccurrenceConformance"/> on a single node, each test on
/// a database file of its own.
/// </summary>
[Trait("Req", "TECH-42")]
public sealed class SqliteStoppedOccurrenceConformanceTests : StoppedOccurrenceConformance
{
    protected override async Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) => await SqliteConformanceStore.CreateAsync(ct);
}
