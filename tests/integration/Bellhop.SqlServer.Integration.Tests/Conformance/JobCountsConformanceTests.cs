using Bellhop.Storage.Conformance;

namespace Bellhop.SqlServer.Tests.Conformance;

/// <summary>
/// The SQL Server store counts its jobs by state, and the successes and failed attempts of the window before its time:
/// it runs the conformance suite's <see cref="JobCountsConformance"/>, each test on a database of its own.
/// </summary>
[Trait("Req", "TECH-40")]
public sealed class JobCountsConformanceTests(SqlServerServer server) : JobCountsConformance
{
    protected override async Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) => await SqlServerConformanceStore.CreateAsync(server);
}
