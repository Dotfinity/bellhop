using Bellhop.SqlServer.Tests.TestSupport;

namespace Bellhop.RedisNotifications.Tests;

/// <summary>Two nodes on one SQL Server database with UseRedisNotifications: see <see cref="SqlNotificationTests"/>.</summary>
public sealed class SqlServerNotificationTests(SqlServerServer server, RedisServer redis) : SqlNotificationTests(redis)
{
    private protected override Task<SqlDatabase> CreateDatabaseAsync() => SqlServerDatabase.CreateAsync(server);
}
