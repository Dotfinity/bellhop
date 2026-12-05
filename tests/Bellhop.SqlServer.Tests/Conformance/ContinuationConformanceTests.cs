using Bellhop.Storage.Conformance;

namespace Bellhop.SqlServer.Tests.Conformance;

/// <summary>
/// The SQL Server store keeps continuations and chains, and resolves a continuation in the same write as its parent's
/// outcome: it runs the conformance suite's <see cref="ContinuationConformance"/>, each test on a database of its own.
/// </summary>
[Trait("Req", "TECH-40")]
public sealed class ContinuationConformanceTests(SqlServerServer server) : ContinuationConformance
{
    protected override async Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) => await SqlServerConformanceStore.CreateAsync(server);
}
