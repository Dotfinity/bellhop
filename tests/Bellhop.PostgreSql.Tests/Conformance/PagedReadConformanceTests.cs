using Bellhop.Storage.Conformance;

namespace Bellhop.PostgreSql.Tests.Conformance;

/// <summary>
/// The PostgreSQL store pages its nodes, recurring jobs, API keys and queues: it runs the conformance suite's <see cref="PagedReadConformance"/>, each test on a database of
/// its own.
/// </summary>
[Trait("Req", "TECH-37")]
public sealed class PagedReadConformanceTests(PostgresServer server) : PagedReadConformance
{
    protected override async Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) => await PostgresConformanceStore.CreateAsync(server);
}
