using Bellhop.SqlServer.Schema;
using Bellhop.Storage;
using Microsoft.Extensions.Logging;

namespace Bellhop.SqlServer.Tests.TestSupport;

// The suite's server and the test database's helpers, which only this project has.
internal sealed partial class SqlServerConformanceStore
{
    /// <summary>The store's database, for what a test writes or reads by SQL.</summary>
    public TestDatabase Db => (TestDatabase)_database;

    /// <summary>Creates a database of its own on <paramref name="server"/> and migrates the store's schema in it.</summary>
    /// <param name="server">The suite's server.</param>
    /// <param name="loggerFactory">Gives the stores their loggers, for what they log; none when null.</param>
    /// <param name="readCommittedSnapshot">Creates the database with READ_COMMITTED_SNAPSHOT on, as Azure SQL Database has it.</param>
    /// <param name="configure">Adds to the Bellhop configuration of every store, such as Redis notifications; nothing when null.</param>
    public static async Task<SqlServerConformanceStore> CreateAsync(
        SqlServerServer server, ILoggerFactory? loggerFactory = null, bool readCommittedSnapshot = false, Action<BellhopBuilder>? configure = null)
    {
        var db = await server.CreateDatabaseAsync(readCommittedSnapshot);
        return await CreateAsync(db.ConnectionString, db, loggerFactory, configure, TestContext.Current.CancellationToken);
    }

    /// <summary>
    /// Creates a database of its own on <paramref name="server"/> holding the store's migrations up to
    /// <paramref name="version"/> alone, as a node of an earlier release left it, and puts the store on it as it is, as a
    /// node with AutoMigrate off runs on it.
    /// </summary>
    /// <param name="server">The suite's server.</param>
    /// <param name="version">The last migration applied.</param>
    public static async Task<SqlServerConformanceStore> CreateAtVersionAsync(SqlServerServer server, int version)
    {
        var db = await server.CreateDatabaseAsync();
        try
        {
            foreach (var migration in EmbeddedMigrations.All.Where(m => m.Version <= version))
            {
                await db.ExecuteAsync($"BEGIN TRANSACTION;\n{migration.Render("bellhop")}\nCOMMIT TRANSACTION;");
            }
        }
        catch
        {
            await db.DisposeAsync();
            throw;
        }

        return new SqlServerConformanceStore(
            db.ConnectionString, db, loggerFactory: null, configure: null, Services(db.ConnectionString, null, StoreNamespace.Default, null));
    }
}
