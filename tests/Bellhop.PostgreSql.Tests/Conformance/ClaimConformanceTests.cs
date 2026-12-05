using Bellhop.Storage.Conformance;

namespace Bellhop.PostgreSql.Tests.Conformance;

/// <summary>
/// The PostgreSQL store gives a job one claim however many nodes claim it at once, and takes each expired lease back
/// once: it runs the conformance suite's <see cref="ClaimConformance"/>, each test on a database of its own.
/// </summary>
[Trait("Req", "TECH-37")]
public sealed class ClaimConformanceTests(PostgresServer server) : ClaimConformance
{
    protected override async Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) => await PostgresConformanceStore.CreateAsync(server);
}
