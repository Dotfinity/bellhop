using Microsoft.Data.Sqlite;
using SQLitePCL;

namespace Bellhop.Sqlite.Tests.TestSupport;

/// <summary>
/// Records every statement SQLite runs on a store's pooled connections, through SQLite's trace hook, without a hook in
/// the store: the trace is set on connections of the store's own pool, which the store then takes from the pool.
/// </summary>
/// <remarks>
/// Microsoft.Data.Sqlite pools connections by their connection string, and a pooled connection keeps its SQLite handle,
/// with the trace set on it, between uses. The store's pool is the one of the connection string it is given with
/// foreign keys turned on. Each recorded statement is one call into SQLite, a transaction's BEGIN and COMMIT included.
/// </remarks>
internal sealed class SqliteStatementTrace
{
    private readonly List<string> _statements = [];

    // Kept so the callback lives as long as the handles it is set on.
    private readonly strdelegate_trace _callback;
    private volatile bool _recording;

    private SqliteStatementTrace() => _callback = Record;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>
    /// Sets the trace on <paramref name="connections"/> connections of the pool of the store that
    /// <paramref name="connectionString"/> was given to, opened at once so each is a handle of its own, then returns them
    /// to the pool. A store that needs no more connections at once than that runs every statement on a traced one.
    /// </summary>
    public static async Task<SqliteStatementTrace> AttachAsync(string connectionString, int connections)
    {
        var trace = new SqliteStatementTrace();
        var storePool = new SqliteConnectionStringBuilder(connectionString) { ForeignKeys = true }.ToString();
        var opened = new List<SqliteConnection>();
        try
        {
            for (var i = 0; i < connections; i++)
            {
                var connection = new SqliteConnection(storePool);
                opened.Add(connection);
                await connection.OpenAsync(Ct);
                raw.sqlite3_trace(connection.Handle, trace._callback, null);
            }
        }
        finally
        {
            foreach (var connection in opened)
            {
                await connection.DisposeAsync();
            }
        }

        return trace;
    }

    /// <summary>Runs <paramref name="action"/>, and returns the statements SQLite ran on the traced connections meanwhile.</summary>
    public async Task<IReadOnlyList<string>> RecordAsync(Func<Task> action)
    {
        lock (_statements)
        {
            _statements.Clear();
        }

        _recording = true;
        try
        {
            await action();
        }
        finally
        {
            _recording = false;
        }

        lock (_statements)
        {
            return [.. _statements];
        }
    }

    /// <summary>
    /// Clears what was recorded and records from now on, for a test that watches with <see cref="HasRun"/> for a
    /// statement of a call it starts after this, such as a write's BEGIN, which shows the write holds the store's write
    /// gate and is waiting for SQLite's write lock.
    /// </summary>
    public void StartRecording()
    {
        lock (_statements)
        {
            _statements.Clear();
        }

        _recording = true;
    }

    /// <summary>Whether a statement starting with <paramref name="start"/> was recorded since recording last started.</summary>
    public bool HasRun(string start)
    {
        lock (_statements)
        {
            return _statements.Exists(s => s.StartsWith(start, StringComparison.Ordinal));
        }
    }

    private void Record(object userData, string statement)
    {
        if (_recording)
        {
            lock (_statements)
            {
                _statements.Add(statement);
            }
        }
    }
}
