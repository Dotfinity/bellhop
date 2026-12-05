using Bellhop.Storage.Conformance;

namespace Bellhop.PostgreSql.Tests.Conformance;

/// <summary>
/// The PostgreSQL store keeps a recurring job's validity window and its configuration origin with its definition, in
/// the columns migration 4 adds: it runs the conformance suite's <see cref="RecurringDefinitionConformance"/>, each test
/// on a database of its own.
/// </summary>
[Trait("Req", "TECH-37")]
public sealed class RecurringDefinitionStoreTests(PostgresServer server) : RecurringDefinitionConformance
{
    protected override async Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) => await PostgresConformanceStore.CreateAsync(server);
}
