using Bellhop.Storage.Conformance;

namespace Bellhop.Sqlite.Tests.Conformance;

/// <summary>The SQLite store runs the conformance suite's <see cref="ThrottleKeyConformance"/> on a single node, each test on a database file of its own.</summary>
[Trait("Req", "TECH-42")]
public sealed class SqliteThrottleKeyConformanceTests : ThrottleKeyConformance
{
    protected override async Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) => await SqliteConformanceStore.CreateAsync(ct);
}
