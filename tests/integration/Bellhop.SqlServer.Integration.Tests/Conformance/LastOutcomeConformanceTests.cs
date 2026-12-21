using Bellhop.Storage.Conformance;

namespace Bellhop.SqlServer.Tests.Conformance;

/// <summary>
/// The SQL Server store records a recurring job's last outcome in the write that caused it: it runs the conformance
/// suite's <see cref="LastOutcomeConformance"/>, each test on a database of its own.
/// </summary>
[Trait("Req", "TECH-40")]
public sealed class LastOutcomeConformanceTests(SqlServerServer server) : LastOutcomeConformance
{
    protected override async Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) => await SqlServerConformanceStore.CreateAsync(server);
}
