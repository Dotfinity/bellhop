using Bellhop.Storage.Conformance;

namespace Bellhop.PostgreSql.Tests.Conformance;

/// <summary>
/// The PostgreSQL store keeps a job's tags, correlation id and parameters, and its index entries: it runs the
/// conformance suite's <see cref="TagConformance"/>, each test on a database of its own.
/// </summary>
[Trait("Req", "TECH-37")]
public sealed class TagStoreTests(PostgresServer server) : TagConformance
{
    protected override async Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) => await PostgresConformanceStore.CreateAsync(server);
}
