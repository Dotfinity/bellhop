using Bellhop.Storage.Conformance;

namespace Bellhop.PostgreSql.Tests.Conformance;

/// <summary>
/// The PostgreSQL store reads the tags in use with their counts, by the store's own cursor: it runs the conformance suite's <see cref="TagSummaryConformance"/>, each test on a database of
/// its own.
/// </summary>
[Trait("Req", "TECH-37")]
public sealed class TagSummaryConformanceTests(PostgresServer server) : TagSummaryConformance
{
    protected override async Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) => await PostgresConformanceStore.CreateAsync(server);
}
