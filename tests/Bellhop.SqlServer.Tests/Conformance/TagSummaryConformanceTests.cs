using Bellhop.Storage.Conformance;

namespace Bellhop.SqlServer.Tests.Conformance;

/// <summary>
/// The SQL Server store reads the tags in use with their counts, by the store's own cursor: it runs the conformance suite's <see cref="TagSummaryConformance"/>, each test on a database of
/// its own.
/// </summary>
[Trait("Req", "TECH-40")]
public sealed class TagSummaryConformanceTests(SqlServerServer server) : TagSummaryConformance
{
    protected override async Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) => await SqlServerConformanceStore.CreateAsync(server);
}
