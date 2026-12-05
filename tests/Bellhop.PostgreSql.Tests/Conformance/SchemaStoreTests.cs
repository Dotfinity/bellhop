using Bellhop.Storage.Conformance;

namespace Bellhop.PostgreSql.Tests.Conformance;

/// <summary>
/// The PostgreSQL store reports its schema at the version it expects, migrates it again to no effect, and reports
/// the same capabilities every time: it runs the conformance suite's <see cref="SchemaConformance"/>, each test on a database of its own.
/// </summary>
[Trait("Req", "TECH-37")]
public sealed class SchemaStoreTests(PostgresServer server) : SchemaConformance
{
    protected override async Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) => await PostgresConformanceStore.CreateAsync(server);
}
