using Bellhop.PostgreSql.Tests.TestSupport;

namespace Bellhop.RedisNotifications.Tests;

/// <summary>
/// Two nodes on one PostgreSQL database with UseRedisNotifications through a Redis outage: see
/// <see cref="SqlOutageTests"/>. The worker's own LISTEN is muted, so only Redis or its poll can end its wait.
/// </summary>
public sealed class PostgreSqlOutageTests(PostgresServer server, DedicatedRedisServer redis) : SqlOutageTests(redis), IClassFixture<DedicatedRedisServer>
{
    private protected override Task<SqlDatabase> CreateDatabaseAsync() => PostgresDatabase.CreateAsync(server);
}
