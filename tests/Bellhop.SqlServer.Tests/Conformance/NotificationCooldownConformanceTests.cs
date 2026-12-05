using Bellhop.Storage.Conformance;

namespace Bellhop.SqlServer.Tests.Conformance;

/// <summary>
/// The SQL Server store's decision of a rule's firing and its digests of ended rule cooldowns, judged by the database's
/// clock: it runs the conformance suite's <see cref="NotificationCooldownConformance"/>, each test on a database of its
/// own.
/// </summary>
[Trait("Req", "TECH-40")]
public sealed class NotificationCooldownConformanceTests(SqlServerServer server) : NotificationCooldownConformance
{
    protected override async Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) => await SqlServerConformanceStore.CreateAsync(server);
}
