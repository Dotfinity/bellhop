using Bellhop.Storage.Conformance;

namespace Bellhop.Sqlite.Tests.Conformance;

/// <summary>
/// The SQLite store records a recurring job's last outcome in the write that caused it: it runs the conformance suite's
/// <see cref="LastOutcomeConformance"/> on a single node, each test on a database file of its own.
/// </summary>
[Trait("Req", "TECH-42")]
public sealed class SqliteLastOutcomeConformanceTests : LastOutcomeConformance
{
    protected override async Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) => await SqliteConformanceStore.CreateAsync(ct);
}
