using Bellhop.Storage.Conformance;

namespace Bellhop.PostgreSql.Tests.Conformance;

/// <summary>
/// The PostgreSQL store lands one trigger per due instant however many nodes trigger it, through its compare-and-set,
/// and starts each waiting occurrence and removes each expired miss record once: it runs the conformance suite's
/// <see cref="RecurringTriggerConformance"/>, each test on a database of its own.
/// </summary>
[Trait("Req", "TECH-37")]
public sealed class RecurringTriggerStoreTests(PostgresServer server) : RecurringTriggerConformance
{
    protected override async Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) => await PostgresConformanceStore.CreateAsync(server);
}
