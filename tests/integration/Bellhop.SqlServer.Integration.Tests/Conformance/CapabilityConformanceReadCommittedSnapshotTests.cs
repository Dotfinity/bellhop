using Bellhop.Storage.Conformance;

namespace Bellhop.SqlServer.Tests.Conformance;

/// <summary>
/// With READ_COMMITTED_SNAPSHOT on, Azure SQL Database's default, the SQL Server store still creates jobs in an
/// application's transaction, as its capabilities promise, and promises no push notifications: it runs the conformance
/// suite's <see cref="CapabilityConformance"/>, each test on a database of its own with the option on.
/// </summary>
[Trait("Req", "TECH-40")]
public sealed class CapabilityConformanceReadCommittedSnapshotTests(SqlServerServer server) : CapabilityConformance
{
    protected override async Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) =>
        await SqlServerConformanceStore.CreateAsync(server, readCommittedSnapshot: true);
}
