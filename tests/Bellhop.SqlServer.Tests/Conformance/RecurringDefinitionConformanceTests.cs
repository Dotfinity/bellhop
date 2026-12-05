using Bellhop.Storage.Conformance;

namespace Bellhop.SqlServer.Tests.Conformance;

/// <summary>
/// The SQL Server store keeps a recurring job's validity window and its configuration origin with its definition: it
/// runs the conformance suite's <see cref="RecurringDefinitionConformance"/>, each test on a database of its own.
/// </summary>
[Trait("Req", "TECH-40")]
public sealed class RecurringDefinitionConformanceTests(SqlServerServer server) : RecurringDefinitionConformance
{
    protected override async Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) => await SqlServerConformanceStore.CreateAsync(server);
}
