using Bellhop.PostgreSql.Tests.TestSupport;
using Bellhop.Storage;

namespace Bellhop.RedisNotifications.Tests.TestSupport;

/// <summary>A PostgreSQL database of one test's own; each node's store has its own data source, as in another process.</summary>
internal sealed class PostgresDatabase : SqlDatabase
{
    private readonly TestDatabase _database;

    private PostgresDatabase(TestDatabase database, IJobStore truth)
        : base(truth) => _database = database;

    public static async Task<SqlDatabase> CreateAsync(PostgresServer server)
    {
        var database = await server.CreateDatabaseAsync();
        try
        {
            return new PostgresDatabase(database, await database.CreateMigratedStoreAsync());
        }
        catch
        {
            await database.DisposeAsync();
            throw;
        }
    }

    protected override IJobStore Open(string node) => _database.CreateStore();

    protected override ValueTask DropAsync() => _database.DisposeAsync();
}
