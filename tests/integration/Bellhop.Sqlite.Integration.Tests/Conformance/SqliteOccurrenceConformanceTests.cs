using Bellhop.Storage.Conformance;

namespace Bellhop.Sqlite.Tests.Conformance;

/// <summary>
/// The SQLite store decides each occurrence of a recurring job against the earlier ones of its name, and starts the
/// waiting ones in turn: it runs the conformance suite's <see cref="OccurrenceConformance"/> on a single node, each
/// test on a database file of its own.
/// </summary>
[Trait("Req", "TECH-42")]
public sealed class SqliteOccurrenceConformanceTests : OccurrenceConformance
{
    protected override async Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) => await SqliteConformanceStore.CreateAsync(ct);
}
