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
}
