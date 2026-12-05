using Bellhop.Storage.Conformance;

namespace Bellhop.SqlServer.Tests.Conformance;

/// <summary>
/// With READ_COMMITTED_SNAPSHOT on, Azure SQL Database's default, the SQL Server store still evaluates notification
/// rules on fixed event positions: it runs the conformance suite's <see cref="NotificationEvaluationConformance"/>,
/// each test on a database of its own with the option on.
/// </summary>
[Trait("Req", "TECH-40")]
public sealed class NotificationEvaluationConformanceReadCommittedSnapshotTests(SqlServerServer server) : NotificationEvaluationConformance
{
    protected override async Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) =>
        await SqlServerConformanceStore.CreateAsync(server, readCommittedSnapshot: true);
}
