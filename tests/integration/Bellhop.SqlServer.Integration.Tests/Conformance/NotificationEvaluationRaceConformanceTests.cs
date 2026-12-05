using Bellhop.Storage.Conformance;

namespace Bellhop.SqlServer.Tests.Conformance;

/// <summary>
/// The SQL Server store's rule evaluations as the lease moves between alerts nodes: it runs the conformance suite's
/// <see cref="NotificationEvaluationRaceConformance"/>, each test on a database of its own.
/// </summary>
[Trait("Req", "TECH-40")]
public sealed class NotificationEvaluationRaceConformanceTests(SqlServerServer server) : NotificationEvaluationRaceConformance
{
    // Each step of a random run evaluates rules on the database, so it runs fewer random runs than the suite asks.
    protected override int RandomRuns => 4;

    protected override async Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) => await SqlServerConformanceStore.CreateAsync(server);
}
