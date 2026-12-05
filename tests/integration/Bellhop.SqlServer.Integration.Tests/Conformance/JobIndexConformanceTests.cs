using Bellhop.Storage.Conformance;

namespace Bellhop.SqlServer.Tests.Conformance;

/// <summary>
/// The SQL Server store keeps its secondary index entries once each, pages them in one strict order and compares them
/// exactly: it runs the conformance suite's <see cref="JobIndexConformance"/>, each test on a database of its own.
/// </summary>
[Trait("Req", "TECH-40")]
public sealed class JobIndexConformanceTests(SqlServerServer server) : JobIndexConformance
{
    protected override async Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) => await SqlServerConformanceStore.CreateAsync(server);
}
