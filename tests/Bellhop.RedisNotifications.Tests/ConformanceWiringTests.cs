using Bellhop.PostgreSql.Tests.TestSupport;
using Bellhop.Redis.Notifications;
using Bellhop.SqlServer.Tests.TestSupport;
using Bellhop.Storage;
using Bellhop.Storage.Conformance;

namespace Bellhop.RedisNotifications.Tests;

/// <summary>
/// The conformance runs with Redis notifications really run on the wrapper: every store the SQL adapters create with
/// notifications on, the suite's own, another node's and another namespace's, is the notifying store, which reports
/// push notifications.
/// </summary>
public sealed class ConformanceWiringTests(SqlServerServer sqlServer, PostgresServer postgres, RedisServer redis)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "TECH-105")]
    [Trait("Req", "REQ-516")]
    public async Task EveryStoreTheSqlAdaptersCreate_HasRedisNotifications()
    {
        await using var onSqlServer = await SqlServerConformanceStore.CreateAsync(sqlServer, configure: ConformanceNotifications.On(redis));
        await using var onPostgres = await PostgresConformanceStore.CreateAsync(postgres, configure: ConformanceNotifications.On(redis));

        foreach (var conformance in new ConformanceStore[] { onSqlServer, onPostgres })
        {
            conformance.Store.Should().BeOfType<RedisNotifyingJobStore>();
            (await conformance.OpenNodeAsync(Ct)).Should().BeOfType<RedisNotifyingJobStore>();
            (await conformance.ForNamespaceAsync("orders", Ct)).Should().BeOfType<RedisNotifyingJobStore>();
            (await conformance.Store.GetCapabilitiesAsync(Ct)).Should().HaveFlag(StoreCapabilities.PushNotifications);
        }
    }
}
