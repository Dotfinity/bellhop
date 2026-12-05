using Bellhop.Storage.Conformance;

namespace Bellhop.SqlServer.Tests.Conformance;

/// <summary>
/// Random runs of batches mixed with every way a job's state changes on the SQL Server store, under the conformance
/// suite's <see cref="BatchPropertyConformance"/>, each run on a database of its own.
/// </summary>
[Trait("Req", "TECH-40")]
public sealed class BatchPropertyConformanceTests(SqlServerServer server) : BatchPropertyConformance
{
    // Each step reads every job back from the database, so it runs fewer random runs than the suite asks.
    protected override int RandomRuns => 3;

    protected override async Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) => await SqlServerConformanceStore.CreateAsync(server);
}
