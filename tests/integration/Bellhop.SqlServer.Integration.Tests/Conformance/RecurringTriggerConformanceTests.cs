using Bellhop.Storage.Conformance;

namespace Bellhop.SqlServer.Tests.Conformance;

/// <summary>
/// The SQL Server store lands one trigger per due instant however many nodes trigger it, through its compare-and-set,
/// and starts each waiting occurrence and removes each expired miss record once: it runs the conformance suite's <see
/// cref="RecurringTriggerConformance"/>, each test on a database of its own.
/// </summary>
[Trait("Req", "TECH-40")]
public sealed class RecurringTriggerConformanceTests(SqlServerServer server) : RecurringTriggerConformance
{
    protected override async Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) => await SqlServerConformanceStore.CreateAsync(server);
}
