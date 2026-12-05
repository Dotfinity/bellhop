using Bellhop.Storage.Conformance;

namespace Bellhop.PostgreSql.Tests.Conformance;

/// <summary>
/// The PostgreSQL store keeps a job's typed parameters as created, replaced by a run's outcome and kept by a
/// requeue: it runs the conformance suite's <see cref="ParameterConformance"/>, each test on a database of its own.
/// </summary>
[Trait("Req", "TECH-37")]
public sealed class ParameterStoreTests(PostgresServer server) : ParameterConformance
{
    protected override async Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) => await PostgresConformanceStore.CreateAsync(server);
}
