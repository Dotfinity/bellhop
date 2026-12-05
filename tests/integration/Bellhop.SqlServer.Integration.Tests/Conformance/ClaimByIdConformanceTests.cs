using Bellhop.Storage.Conformance;

namespace Bellhop.SqlServer.Tests.Conformance;

/// <summary>
/// Claiming one given job, which Inline execution does for the job its enqueue just created, on the SQL Server store:
/// it runs the conformance suite's <see cref="ClaimByIdConformance"/>, each test on a database of its own.
/// </summary>
[Trait("Req", "TECH-40")]
public sealed class ClaimByIdConformanceTests(SqlServerServer server) : ClaimByIdConformance
{
    protected override async Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) => await SqlServerConformanceStore.CreateAsync(server);
}
