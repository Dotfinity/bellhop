using Bellhop.SqlServer.Tests.TestSupport;
using Bellhop.Storage.Conformance;

namespace Bellhop.RedisNotifications.Tests.Conformance;

/// <summary>
/// The SQL Server store, with UseRedisNotifications on every store the adapter creates, runs the conformance suite's
/// <see cref="RecurringHistoryConformance"/>, each test on a database and a Redis prefix of its own.
/// </summary>
[Trait("Req", "TECH-105")]
[Trait("Req", "TECH-40")]
public sealed class SqlServerRecurringHistoryConformanceTests(SqlServerServer server, RedisServer redis) : RecurringHistoryConformance
{
    protected override async Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) =>
        await SqlServerConformanceStore.CreateAsync(server, configure: ConformanceNotifications.On(redis));
}
