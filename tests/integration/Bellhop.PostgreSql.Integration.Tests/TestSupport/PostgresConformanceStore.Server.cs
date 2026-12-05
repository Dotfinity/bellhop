using Bellhop.PostgreSql.Schema;
using Microsoft.Extensions.Logging;

namespace Bellhop.PostgreSql.Tests.TestSupport;

// The suite's server and the test database's helpers, which only this project has: the acceptance run compiles the
// adapter without this part.
internal sealed partial class PostgresConformanceStore
{
    /// <summary>The store's database, for what a test writes or reads by SQL.</summary>
    public TestDatabase Db => (TestDatabase)_database;

    /// <summary>Creates a database of its own on <paramref name="server"/> and migrates the store's schema in it.</summary>
    /// <param name="server">The suite's server.</param>
    /// <param name="loggerFactory">Gives the stores their loggers, for what they log; none when null.</param>
    /// <param name="configure">Adds to the Bellhop configuration of every store, such as Redis notifications; nothing when null.</param>
    public static async Task<PostgresConformanceStore> CreateAsync(
        PostgresServer server, ILoggerFactory? loggerFactory = null, Action<BellhopBuilder>? configure = null)
    {
        var db = await server.CreateDatabaseAsync();
        return await CreateAsync(db.ConnectionString, db, loggerFactory, migrate: true, configure, TestContext.Current.CancellationToken);
    }

    /// <summary>
    /// Creates a database of its own on <paramref name="server"/> holding the store's migrations up to
    /// <paramref name="version"/> alone, as a node of an earlier release left it, and puts the store on it as it is, as a
    /// node with AutoMigrate off runs on it.
    /// </summary>
    /// <param name="server">The suite's server.</param>
    /// <param name="version">The last migration applied.</param>
    public static async Task<PostgresConformanceStore> CreateAtVersionAsync(PostgresServer server, int version)
    {
        var db = await server.CreateDatabaseAsync();
        try
        {
            foreach (var migration in EmbeddedMigrations.All.Where(m => m.Version <= version))
            {
                await db.ExecuteAsync($"BEGIN;\n{migration.Render("bellhop")}\nCOMMIT;");
            }
        }
        catch
        {
            await db.DisposeAsync();
            throw;
        }

        return await CreateAsync(db.ConnectionString, db, loggerFactory: null, migrate: false, TestContext.Current.CancellationToken);
    }
}
