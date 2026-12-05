using Bellhop.Storage.Conformance;

namespace Bellhop.SqlServer.Tests.Conformance;

/// <summary>
/// The SQL Server store creates jobs in an application's transaction, as its capabilities promise, and promises no push
/// notifications: it runs the conformance suite's <see cref="CapabilityConformance"/>, each test on a database of its
/// own.
/// </summary>
[Trait("Req", "TECH-40")]
public sealed class CapabilityConformanceTests(SqlServerServer server) : CapabilityConformance
{
    protected override async Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) => await SqlServerConformanceStore.CreateAsync(server);
}
