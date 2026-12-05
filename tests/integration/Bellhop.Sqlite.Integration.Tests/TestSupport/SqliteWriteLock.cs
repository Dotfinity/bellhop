using Microsoft.Data.Sqlite;

namespace Bellhop.Sqlite.Tests.TestSupport;

/// <summary>
/// SQLite's write lock on a test database, held by a connection of the test's own in a write transaction
/// (<c>BEGIN IMMEDIATE</c>) until it is released, committed or disposed.
/// </summary>
internal sealed class SqliteWriteLock : IAsyncDisposable
{
    private readonly SqliteConnection _connection;
    private bool _open = true;

    private SqliteWriteLock(SqliteConnection connection) => _connection = connection;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Takes the write lock.</summary>
    /// <param name="db">The database.</param>
    /// <param name="writeAheadLogging">
    /// Whether to turn on write-ahead logging first, as a node's migration and the DBA script do; false leaves a new file
    /// in SQLite's default rollback journal.
    /// </param>
    public static async Task<SqliteWriteLock> TakeAsync(SqliteTestDatabase db, bool writeAheadLogging = true)
    {
        var connection = await db.OpenAsync();
        var holder = new SqliteWriteLock(connection);
        try
        {
            if (writeAheadLogging)
            {
                await holder.ExecuteAsync("PRAGMA journal_mode = WAL");
            }

            await holder.ExecuteAsync("BEGIN IMMEDIATE");
            return holder;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    /// <summary>Runs SQL inside the write transaction.</summary>
    public async Task ExecuteAsync(string sql)
    {
        await using var command = _connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(Ct);
    }

    /// <summary>Commits what the transaction wrote, which releases the lock.</summary>
    public Task CommitAsync() => EndAsync("COMMIT");

    /// <summary>Rolls back what the transaction wrote, which releases the lock.</summary>
    public Task ReleaseAsync() => EndAsync("ROLLBACK");

    public async ValueTask DisposeAsync()
    {
        try
        {
            await ReleaseAsync();
        }
        finally
        {
            await _connection.DisposeAsync();
        }
    }

    private async Task EndAsync(string sql)
    {
        if (_open)
        {
            _open = false;
            await ExecuteAsync(sql);
        }
    }
}
