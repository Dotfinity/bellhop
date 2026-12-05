using Bellhop.Storage.Conformance;

namespace Bellhop.SqlServer.Tests.Conformance;

/// <summary>
/// The SQL Server store's jobs-list read, which the dashboard's jobs list pages through: it runs the conformance
/// suite's <see cref="QueryJobsConformance"/>, each test on a database of its own.
/// </summary>
[Trait("Req", "TECH-40")]
public sealed class QueryJobsConformanceTests(SqlServerServer server) : QueryJobsConformance
{
    protected override async Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) => await SqlServerConformanceStore.CreateAsync(server);
}
