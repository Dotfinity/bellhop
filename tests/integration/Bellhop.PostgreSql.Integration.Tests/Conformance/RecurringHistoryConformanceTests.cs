using Bellhop.Storage.Conformance;

namespace Bellhop.PostgreSql.Tests.Conformance;

/// <summary>
/// The PostgreSQL store reads a recurring job's latest occurrences, newest first, with their jobs' state and latest
/// attempt: it runs the conformance suite's <see cref="RecurringHistoryConformance"/>, each test on a database of its own.
/// </summary>
[Trait("Req", "TECH-37")]
public sealed class RecurringHistoryConformanceTests(PostgresServer server) : RecurringHistoryConformance
{
    protected override async Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) => await PostgresConformanceStore.CreateAsync(server);
}
