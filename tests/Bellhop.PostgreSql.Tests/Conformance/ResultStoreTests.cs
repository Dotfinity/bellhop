using Bellhop.Storage.Conformance;

namespace Bellhop.PostgreSql.Tests.Conformance;

/// <summary>
/// The PostgreSQL store's job results, kept on the job's row: it runs the conformance suite's
/// <see cref="ResultConformance"/>, each test on a database of its own.
/// </summary>
[Trait("Req", "TECH-37")]
public sealed class ResultStoreTests(PostgresServer server) : ResultConformance
{
    protected override async Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) => await PostgresConformanceStore.CreateAsync(server);
}
