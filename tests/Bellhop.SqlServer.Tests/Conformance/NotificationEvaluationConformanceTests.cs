using Bellhop.Storage.Conformance;

namespace Bellhop.SqlServer.Tests.Conformance;

/// <summary>
/// The SQL Server store's evaluation of notification rules: it runs the conformance suite's <see
/// cref="NotificationEvaluationConformance"/>, each test on a database of its own, where before each evaluation the
/// checks wait until no transaction that wrote at or below the database's last rowversion is still open.
/// </summary>
[Trait("Req", "TECH-40")]
public sealed class NotificationEvaluationConformanceTests(SqlServerServer server) : NotificationEvaluationConformance
{
    protected override async Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) => await SqlServerConformanceStore.CreateAsync(server);
}
