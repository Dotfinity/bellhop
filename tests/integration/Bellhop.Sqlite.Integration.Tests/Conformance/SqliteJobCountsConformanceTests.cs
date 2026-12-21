using Bellhop.Storage.Conformance;

namespace Bellhop.Sqlite.Tests.Conformance;

/// <summary>
/// The SQLite store counts its jobs by state, and the successes and failed attempts of the window before its time: it
/// runs the conformance suite's <see cref="JobCountsConformance"/> on a single node, each test on a database file of
/// its own.
/// </summary>
[Trait("Req", "TECH-42")]
public sealed class SqliteJobCountsConformanceTests : JobCountsConformance
{
    protected override async Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) => await SqliteConformanceStore.CreateAsync(ct);
}
