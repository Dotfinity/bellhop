using Bellhop.Storage.Conformance;

namespace Bellhop.PostgreSql.Tests.Conformance;

/// <summary>
/// The PostgreSQL store keeps dashboard API key records, each name and hash held by one key of its namespace, however
/// many nodes create, revoke or expire them at once: it runs the conformance suite's <see cref="ApiKeyConformance"/>,
/// each test on a database of its own.
/// </summary>
[Trait("Req", "TECH-37")]
public sealed class ApiKeyConformanceTests(PostgresServer server) : ApiKeyConformance
{
    protected override async Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) => await PostgresConformanceStore.CreateAsync(server);
}
