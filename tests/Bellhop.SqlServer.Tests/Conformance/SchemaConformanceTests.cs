using Bellhop.Storage.Conformance;

namespace Bellhop.SqlServer.Tests.Conformance;

/// <summary>
/// The SQL Server store reports its schema at the version it expects, migrates it again to no effect, and reports the
/// same capabilities every time: it runs the conformance suite's <see cref="SchemaConformance"/>, each test on a
/// database of its own.
/// </summary>
[Trait("Req", "TECH-40")]
public sealed class SchemaConformanceTests(SqlServerServer server) : SchemaConformance
{
    protected override async Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) => await SqlServerConformanceStore.CreateAsync(server);
}
