using Bellhop.PostgreSql.Tests.TestSupport;
using Bellhop.Storage.Conformance;

namespace Bellhop.RedisNotifications.Tests.Conformance;

/// <summary>
/// The PostgreSQL store, with UseRedisNotifications on every store the adapter creates, runs the conformance suite's
/// <see cref="NotificationEvaluationConformance"/>, each test on a database and a Redis prefix of its own.
/// </summary>
[Trait("Req", "TECH-105")]
[Trait("Req", "TECH-37")]
public sealed class PostgreSqlNotificationEvaluationConformanceTests(PostgresServer server, RedisServer redis) : NotificationEvaluationConformance
{
    protected override async Task<ConformanceStore> CreateStoreAsync(CancellationToken ct) =>
        await PostgresConformanceStore.CreateAsync(server, configure: ConformanceNotifications.On(redis));
}
