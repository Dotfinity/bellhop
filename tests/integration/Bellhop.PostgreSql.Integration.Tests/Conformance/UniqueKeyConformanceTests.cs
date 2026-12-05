using Bellhop.Storage.Conformance;

namespace Bellhop.PostgreSql.Tests.Conformance;

/// <summary>
/// The PostgreSQL store keeps one active job per unique key however many nodes create, reschedule or requeue with
/// it at once: it runs the conformance suite's <see cref="UniqueKeyConformance"/>, each test on a database of its own.
/// </summary>
[Trait("Req", "TECH-37")]
public sealed class UniqueKeyConformanceTests(PostgresServer server) : UniqueKeyConformance
{
    protected override async Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) => await PostgresConformanceStore.CreateAsync(server);
}
