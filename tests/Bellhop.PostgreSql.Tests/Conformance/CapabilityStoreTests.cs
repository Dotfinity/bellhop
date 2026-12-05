using Bellhop.Storage.Conformance;

namespace Bellhop.PostgreSql.Tests.Conformance;

/// <summary>
/// The PostgreSQL store creates jobs in an application's transaction and wakes a node waiting for work, as its
/// capabilities promise: it runs the conformance suite's <see cref="CapabilityConformance"/>, each test on a database of
/// its own.
/// </summary>
[Trait("Req", "TECH-37")]
public sealed class CapabilityStoreTests(PostgresServer server) : CapabilityConformance
{
    protected override async Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) => await PostgresConformanceStore.CreateAsync(server);
}
