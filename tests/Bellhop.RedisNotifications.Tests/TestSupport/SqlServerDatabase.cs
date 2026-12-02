using Bellhop.SqlServer.Tests.TestSupport;
using Bellhop.Storage;

namespace Bellhop.RedisNotifications.Tests.TestSupport;

/// <summary>A SQL Server database of one test's own; each node's store has its own connection pool, as in another process.</summary>
internal sealed class SqlServerDatabase : SqlDatabase
{
    private readonly TestDatabase _database;

    private SqlServerDatabase(TestDatabase database, IJobStore truth)
        : base(truth) => _database = database;

    public static async Task<SqlDatabase> CreateAsync(SqlServerServer server)
    {
        var database = await server.CreateDatabaseAsync();
        try
        {
            return new SqlServerDatabase(database, await database.CreateMigratedStoreAsync());
        }
        catch
        {
            await database.DisposeAsync();
            throw;
        }
    }

    protected override IJobStore Open(string node) => _database.CreateStore(applicationName: $"bellhop-node-{node}");

    protected override ValueTask DropAsync() => _database.DisposeAsync();
}
