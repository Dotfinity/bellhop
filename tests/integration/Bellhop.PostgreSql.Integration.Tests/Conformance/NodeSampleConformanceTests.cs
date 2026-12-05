using Bellhop.Storage.Conformance;

namespace Bellhop.PostgreSql.Tests.Conformance;

/// <summary>
/// The PostgreSQL store keeps node metrics samples, one per node and time, and removes each old one once however many
/// nodes remove them at once: it runs the conformance suite's <see cref="NodeSampleConformance"/>, each test on a
/// database of its own.
/// </summary>
[Trait("Req", "TECH-37")]
public sealed class NodeSampleConformanceTests(PostgresServer server) : NodeSampleConformance
{
    protected override async Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) => await PostgresConformanceStore.CreateAsync(server);
}
