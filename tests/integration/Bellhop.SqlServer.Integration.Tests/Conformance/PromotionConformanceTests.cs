using Bellhop.Storage.Conformance;

namespace Bellhop.SqlServer.Tests.Conformance;

/// <summary>
/// The SQL Server store promotes each due job once however many nodes promote at once, and reports how soon the next one
/// of its namespace falls due within the look-ahead: it runs the conformance suite's <see cref="PromotionConformance"/>,
/// each test on a database of its own.
/// </summary>
[Trait("Req", "TECH-40")]
public sealed class PromotionConformanceTests(SqlServerServer server) : PromotionConformance
{
    protected override async Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) => await SqlServerConformanceStore.CreateAsync(server);
}
