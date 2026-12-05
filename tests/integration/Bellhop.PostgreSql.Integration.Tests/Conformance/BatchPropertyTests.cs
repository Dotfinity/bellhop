using Bellhop.Storage.Conformance;

namespace Bellhop.PostgreSql.Tests.Conformance;

/// <summary>
/// Random runs of batches mixed with every way a job's state changes on the PostgreSQL store, under the conformance
/// suite's <see cref="BatchPropertyConformance"/>, each run on a database of its own.
/// </summary>
[Trait("Req", "TECH-37")]
public sealed class BatchPropertyTests(PostgresServer server) : BatchPropertyConformance
{
    // Each step reads every job back from the database, so it runs fewer random runs than the suite asks.
    protected override int RandomRuns => 3;

    protected override async Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) => await PostgresConformanceStore.CreateAsync(server);
}
