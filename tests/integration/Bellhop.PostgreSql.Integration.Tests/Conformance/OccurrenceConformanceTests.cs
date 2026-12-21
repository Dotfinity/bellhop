using Bellhop.Storage.Conformance;

namespace Bellhop.PostgreSql.Tests.Conformance;

/// <summary>
/// The PostgreSQL store decides each occurrence of a recurring job against the earlier ones of its name, and starts the
/// waiting ones in turn: it runs the conformance suite's <see cref="OccurrenceConformance"/>, each test on a database
/// of its own.
/// </summary>
[Trait("Req", "TECH-37")]
public sealed class OccurrenceConformanceTests(PostgresServer server) : OccurrenceConformance
{
    protected override async Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) => await PostgresConformanceStore.CreateAsync(server);
}
