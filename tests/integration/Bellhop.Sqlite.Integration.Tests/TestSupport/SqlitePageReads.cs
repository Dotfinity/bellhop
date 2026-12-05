using Microsoft.Data.Sqlite;
using SQLitePCL;

namespace Bellhop.Sqlite.Tests.TestSupport;

/// <summary>
/// Counts the pages SQLite fetches on a store's pooled connections, through <c>sqlite3_db_status</c>, without a hook in
/// the store: as <see cref="SqliteStatementTrace"/> does, it opens connections of the store's own pool, keeps their
/// handles and returns them to the pool, which the store then takes.
/// </summary>
internal sealed class SqlitePageReads
{
    private readonly List<sqlite3> _handles = [];

    private SqlitePageReads()
    {
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>
    /// The pages fetched on the handles since they were opened. A fetch the page cache served and one it did not count
    /// alike, so a cache that another connection's write emptied does not change the count.
    /// </summary>
    public long Fetched
    {
        get
        {
            var fetched = 0L;
            foreach (var handle in _handles)
            {
                raw.sqlite3_db_status(handle, raw.SQLITE_DBSTATUS_CACHE_HIT, out var hits, out _, 0).Should().Be(raw.SQLITE_OK);
                raw.sqlite3_db_status(handle, raw.SQLITE_DBSTATUS_CACHE_MISS, out var misses, out _, 0).Should().Be(raw.SQLITE_OK);
                fetched += hits + misses;
            }

            return fetched;
        }
    }

    /// <summary>
    /// Keeps the handles of <paramref name="connections"/> connections of the pool of the store that
    /// <paramref name="connectionString"/> was given to, opened at once so each is a handle of its own, then returns them
    /// to the pool. A store that needs no more connections at once than that fetches every page on a counted one.
    /// </summary>
    public static async Task<SqlitePageReads> AttachAsync(string connectionString, int connections)
    {
        var reads = new SqlitePageReads();
        var storePool = new SqliteConnectionStringBuilder(connectionString) { ForeignKeys = true }.ToString();
        var opened = new List<SqliteConnection>();
        try
        {
            for (var i = 0; i < connections; i++)
            {
                var connection = new SqliteConnection(storePool);
                opened.Add(connection);
                await connection.OpenAsync(Ct);
                reads._handles.Add(connection.Handle!);
            }
        }
        finally
        {
            foreach (var connection in opened)
            {
                await connection.DisposeAsync();
            }
        }

        return reads;
    }
}
