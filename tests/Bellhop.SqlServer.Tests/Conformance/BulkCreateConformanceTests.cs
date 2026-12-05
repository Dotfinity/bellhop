using Bellhop.Storage.Conformance;

namespace Bellhop.SqlServer.Tests.Conformance;

/// <summary>
/// The SQL Server store's bulk create: it runs the conformance suite's <see cref="BulkCreateConformance"/>, each test
/// on a database of its own.
/// </summary>
[Trait("Req", "TECH-40")]
public sealed class BulkCreateConformanceTests(SqlServerServer server) : BulkCreateConformance
{
    protected override async Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) => await SqlServerConformanceStore.CreateAsync(server);
}
