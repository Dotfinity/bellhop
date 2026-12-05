using Bellhop.Storage.Conformance;

namespace Bellhop.SqlServer.Tests.Conformance;

/// <summary>
/// With READ_COMMITTED_SNAPSHOT on, Azure SQL Database's default, the SQL Server store still gives a job one claim
/// however many nodes claim it at once, and takes each expired lease back once: it runs the conformance suite's <see
/// cref="ClaimConformance"/>, each test on a database of its own with the option on.
/// </summary>
[Trait("Req", "TECH-40")]
public sealed class ClaimConformanceReadCommittedSnapshotTests(SqlServerServer server) : ClaimConformance
{
    protected override async Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) =>
        await SqlServerConformanceStore.CreateAsync(server, readCommittedSnapshot: true);
}
