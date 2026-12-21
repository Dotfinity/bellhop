using Bellhop.Storage.Conformance;

namespace Bellhop.PostgreSql.Tests.Conformance;

/// <summary>
/// The PostgreSQL store counts its jobs by state, and the successes and failed attempts of the window before its time:
/// it runs the conformance suite's <see cref="JobCountsConformance"/>, each test on a database of its own.
/// </summary>
[Trait("Req", "TECH-37")]
public sealed class JobCountsConformanceTests(PostgresServer server) : JobCountsConformance
{
    protected override async Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) => await PostgresConformanceStore.CreateAsync(server);
}
