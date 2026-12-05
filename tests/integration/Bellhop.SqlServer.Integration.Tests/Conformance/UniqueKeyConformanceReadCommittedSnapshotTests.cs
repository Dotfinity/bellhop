using Bellhop.Storage.Conformance;

namespace Bellhop.SqlServer.Tests.Conformance;

/// <summary>
/// With READ_COMMITTED_SNAPSHOT on, Azure SQL Database's default, the SQL Server store still keeps one active job per
/// unique key however many nodes create, reschedule or requeue with it at once: it runs the conformance suite's <see
/// cref="UniqueKeyConformance"/>, each test on a database of its own with the option on.
/// </summary>
[Trait("Req", "TECH-40")]
public sealed class UniqueKeyConformanceReadCommittedSnapshotTests(SqlServerServer server) : UniqueKeyConformance
{
    protected override async Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) =>
        await SqlServerConformanceStore.CreateAsync(server, readCommittedSnapshot: true);
}
