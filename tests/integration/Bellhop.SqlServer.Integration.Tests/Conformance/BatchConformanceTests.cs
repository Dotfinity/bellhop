using Bellhop.Storage.Conformance;

namespace Bellhop.SqlServer.Tests.Conformance;

/// <summary>
/// The SQL Server store keeps batches: it runs the conformance suite's <see cref="BatchConformance"/>, each test on a
/// database of its own.
/// </summary>
[Trait("Req", "TECH-40")]
public sealed class BatchConformanceTests(SqlServerServer server) : BatchConformance
{
    protected override async Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) => await SqlServerConformanceStore.CreateAsync(server);
}
