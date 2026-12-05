using Bellhop.Storage.Conformance;

namespace Bellhop.SqlServer.Tests.Conformance;

/// <summary>
/// The SQL Server store keeps jobs and what belongs to them per namespace in one schema, and shares the rest by name:
/// it runs the conformance suite's <see cref="NamespaceConformance"/>, each test on a database of its own with each
/// namespace's store created by <c>UseSqlServer</c>.
/// </summary>
[Trait("Req", "TECH-40")]
public sealed class NamespaceConformanceTests(SqlServerServer server) : NamespaceConformance
{
    protected override async Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) => await SqlServerConformanceStore.CreateAsync(server);
}
