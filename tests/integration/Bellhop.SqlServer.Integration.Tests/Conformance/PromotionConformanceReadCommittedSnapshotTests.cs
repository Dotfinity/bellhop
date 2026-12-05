using Bellhop.Storage.Conformance;

namespace Bellhop.SqlServer.Tests.Conformance;

/// <summary>
/// With READ_COMMITTED_SNAPSHOT on, Azure SQL Database's default, the SQL Server store still promotes each due job once
/// however many nodes promote at once, and reports the next due time its look-ahead reaches: it runs the conformance
/// suite's <see cref="PromotionConformance"/>, each test on a database of its own with the option on.
/// </summary>
[Trait("Req", "TECH-40")]
public sealed class PromotionConformanceReadCommittedSnapshotTests(SqlServerServer server) : PromotionConformance
{
    protected override async Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) =>
        await SqlServerConformanceStore.CreateAsync(server, readCommittedSnapshot: true);
}
