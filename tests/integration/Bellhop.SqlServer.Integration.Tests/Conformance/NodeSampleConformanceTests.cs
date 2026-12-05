using Bellhop.Storage.Conformance;

namespace Bellhop.SqlServer.Tests.Conformance;

/// <summary>
/// The SQL Server store keeps node metrics samples, one per node and time, and removes each old one once however many
/// nodes remove them at once: it runs the conformance suite's <see cref="NodeSampleConformance"/>, each test on a
/// database of its own.
/// </summary>
[Trait("Req", "TECH-40")]
public sealed class NodeSampleConformanceTests(SqlServerServer server) : NodeSampleConformance
{
    protected override async Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) => await SqlServerConformanceStore.CreateAsync(server);
}
