using Bellhop.Storage.Conformance;

namespace Bellhop.SqlServer.Tests.Conformance;

/// <summary>
/// The SQL Server store keeps a job's typed parameters as created, replaced by a run's outcome and kept by a requeue:
/// it runs the conformance suite's <see cref="ParameterConformance"/>, each test on a database of its own.
/// </summary>
[Trait("Req", "TECH-40")]
public sealed class ParameterConformanceTests(SqlServerServer server) : ParameterConformance
{
    protected override async Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) => await SqlServerConformanceStore.CreateAsync(server);
}
