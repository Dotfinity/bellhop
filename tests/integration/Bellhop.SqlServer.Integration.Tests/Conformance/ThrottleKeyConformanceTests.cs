using Bellhop.Storage.Conformance;

namespace Bellhop.SqlServer.Tests.Conformance;

/// <summary>
/// The SQL Server store reads the throttle keys with their settings, holders and waiting jobs: it runs the conformance suite's <see cref="ThrottleKeyConformance"/>, each test on a database of
/// its own.
/// </summary>
[Trait("Req", "TECH-40")]
public sealed class ThrottleKeyConformanceTests(SqlServerServer server) : ThrottleKeyConformance
{
    protected override async Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) => await SqlServerConformanceStore.CreateAsync(server);
}
