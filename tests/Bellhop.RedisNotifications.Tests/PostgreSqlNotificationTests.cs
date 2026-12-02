using Bellhop.PostgreSql.Tests.TestSupport;

namespace Bellhop.RedisNotifications.Tests;

/// <summary>
/// Two nodes on one PostgreSQL database with UseRedisNotifications: see <see cref="SqlNotificationTests"/>. Where a test
/// shows a node was woken by Redis, the node's own LISTEN is muted, so nothing else could have woken it.
/// </summary>
public sealed class PostgreSqlNotificationTests(PostgresServer server, RedisServer redis) : SqlNotificationTests(redis)
{
    private protected override Task<SqlDatabase> CreateDatabaseAsync() => PostgresDatabase.CreateAsync(server);
}
