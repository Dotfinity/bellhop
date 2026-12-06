using Bellhop.SqlServer.Storage;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Bellhop.SqlServer.Tests.TestSupport;

/// <summary>
/// A database of its own for one test on the suite's server. Disposing it drops the database, ending any session still
/// connected to it.
/// </summary>
public sealed class TestDatabase : IAsyncDisposable
{
    // "Cannot drop database because it is currently in use": a session can take the single-user database between the
    // ALTER and the DROP.
    private const int _databaseInUse = 3702;

    private readonly string _adminConnectionString;

    internal TestDatabase(string name, string connectionString, string adminConnectionString)
    {
        Name = name;
        ConnectionString = connectionString;
        _adminConnectionString = adminConnectionString;
    }

    public string Name { get; }

    public string ConnectionString { get; }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>A store on this database, as <c>UseSqlServer</c> creates it, in the default namespace unless one is given.</summary>
    /// <param name="applicationName">
    /// The application name of the store's sessions, which also gives it a connection pool of its own, as a store in
    /// another process has; the database's own pool when null.
    /// </param>
    internal SqlServerJobStore CreateStore(
        string schema = "bellhop",
        ILoggerFactory? loggerFactory = null,
        string namespaceName = Bellhop.Storage.StoreNamespace.Default,
        string? applicationName = null) =>
        new(
            applicationName is null ? ConnectionString : new SqlConnectionStringBuilder(ConnectionString) { ApplicationName = applicationName }.ConnectionString,
            new SqlServerStoreOptions { Schema = schema },
            loggerFactory ?? NullLoggerFactory.Instance,
            namespaceName);

    /// <summary>A store on this database with the schema migrated, for tests of the store's operations.</summary>
    internal async Task<SqlServerJobStore> CreateMigratedStoreAsync()
    {
        var store = CreateStore();
        await store.MigrateAsync(Ct);
        return store;
    }

    /// <summary>A session of the test's own, outside every store.</summary>
    public async Task<SqlConnection> OpenAsync()
    {
        var connection = new SqlConnection(ConnectionString);
        try
        {
            await connection.OpenAsync(Ct);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    /// <summary>Runs SQL in a session of its own, as a DBA applying a script with sqlcmd would.</summary>
    /// <remarks>
    /// With no time limit, as sqlcmd's own: a test's setup, such as seeding thousands of rows, can outlast SqlClient's
    /// 30 s default on a machine busy with the rest of the gate. The test's token still ends it.
    /// </remarks>
    public async Task ExecuteAsync(string sql)
    {
        await using var connection = await OpenAsync();
        await using var command = new SqlCommand(sql, connection) { CommandTimeout = 0 };
        await command.ExecuteNonQueryAsync(Ct);
    }

    /// <summary>
    /// Runs a script of batches separated by <c>GO</c> lines in one session, as <c>sqlcmd -b -i</c> does: the batches in
    /// order, the session's SET options carried from one to the next, stopping at the first error.
    /// </summary>
    public async Task ExecuteScriptAsync(string script)
    {
        await using var connection = await OpenAsync();
        foreach (var batch in Batches(script))
        {
            await using var command = new SqlCommand(batch, connection) { CommandTimeout = 0 };
            await command.ExecuteNonQueryAsync(Ct);
        }
    }

    /// <summary>The script's batches, split at its <c>GO</c> lines; a batch of only white space is left out.</summary>
    public static IReadOnlyList<string> Batches(string script) =>
        [.. System.Text.RegularExpressions.Regex.Split(script.ReplaceLineEndings("\n"), @"^[ \t]*GO[ \t]*$", System.Text.RegularExpressions.RegexOptions.Multiline | System.Text.RegularExpressions.RegexOptions.IgnoreCase)
            .Where(b => !string.IsNullOrWhiteSpace(b))];

    /// <summary>Runs clean-up SQL, which must run also once the test has been cancelled.</summary>
    public async Task CleanUpAsync(string sql)
    {
        await using var connection = new SqlConnection(ConnectionString);
        await connection.OpenAsync(CancellationToken.None);
        await using var command = new SqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(CancellationToken.None);
    }

    public async Task<T> ScalarAsync<T>(string sql)
    {
        await using var connection = await OpenAsync();
        await using var command = new SqlCommand(sql, connection);
        await using var reader = await command.ExecuteReaderAsync(Ct);
        (await reader.ReadAsync(Ct)).Should().BeTrue($"\"{sql}\" returns a row");
        return await reader.GetFieldValueAsync<T>(0, Ct);
    }

    /// <summary>The database server's clock, so a node's fake clock can start where the store's clock is.</summary>
    public Task<DateTimeOffset> NowAsync() => ScalarAsync<DateTimeOffset>("SELECT TODATETIMEOFFSET(SYSUTCDATETIME(), '+00:00')");

    /// <summary>Everything that defines the schema, for comparing two databases: see <see cref="SchemaSnapshot"/>.</summary>
    public async Task<IReadOnlyList<string>> SnapshotAsync(string schema = "bellhop")
    {
        await using var connection = await OpenAsync();
        return await SchemaSnapshot.ReadAsync(connection, schema, Ct);
    }

    /// <summary>Every user object, schema and type of the database that is not in <paramref name="schema"/>.</summary>
    public async Task<IReadOnlyList<string>> ObjectsOutsideAsync(string schema)
    {
        await using var connection = await OpenAsync();
        return await SchemaSnapshot.ObjectsOutsideAsync(connection, schema, Ct);
    }

    /// <summary>
    /// The sessions that hold or wait for the application lock named <paramref name="resource"/> in this database, from
    /// sys.dm_tran_locks, holders first. The view shows a lock's name cut to 32 characters, which the names compared here
    /// fit in;
    /// an underscore in the name matches any one character.
    /// </summary>
    public async Task<IReadOnlyList<(int Session, bool Granted)>> AppLockSessionsAsync(string resource)
    {
        await using var connection = await OpenAsync();
        await using var command = new SqlCommand(
            """
            SELECT request_session_id, CASE WHEN request_status = N'GRANT' THEN 1 ELSE 0 END
            FROM sys.dm_tran_locks
            WHERE resource_type = N'APPLICATION' AND resource_database_id = DB_ID()
                AND resource_description LIKE N'%:[[]' + @resource + N']:%'
            ORDER BY CASE WHEN request_status = N'GRANT' THEN 0 ELSE 1 END, request_session_id
            """,
            connection);
        command.Parameters.Add(new SqlParameter("@resource", System.Data.SqlDbType.NVarChar, 255) { Value = resource });
        var sessions = new List<(int, bool)>();
        await using var reader = await command.ExecuteReaderAsync(Ct);
        while (await reader.ReadAsync(Ct))
        {
            sessions.Add((reader.GetInt32(0), reader.GetInt32(1) == 1));
        }

        return sessions;
    }

    /// <summary>The sessions whose request waits for <paramref name="session"/>, from sys.dm_exec_requests.</summary>
    public async Task<IReadOnlyList<int>> BlockedByAsync(int session)
    {
        await using var connection = await OpenAsync();
        await using var command = new SqlCommand(
            "SELECT session_id FROM sys.dm_exec_requests WHERE blocking_session_id = @session ORDER BY session_id", connection);
        command.Parameters.Add(new SqlParameter("@session", System.Data.SqlDbType.Int) { Value = session });
        var sessions = new List<int>();
        await using var reader = await command.ExecuteReaderAsync(Ct);
        while (await reader.ReadAsync(Ct))
        {
            sessions.Add(reader.GetInt16(0));
        }

        return sessions;
    }

    /// <summary>The application name a session's connection gave, from sys.dm_exec_sessions.</summary>
    public async Task<string> ApplicationOfAsync(int session)
    {
        await using var connection = await OpenAsync();
        await using var command = new SqlCommand("SELECT program_name FROM sys.dm_exec_sessions WHERE session_id = @session", connection);
        command.Parameters.Add(new SqlParameter("@session", System.Data.SqlDbType.Int) { Value = session });
        return (string)(await command.ExecuteScalarAsync(Ct) ?? throw new InvalidOperationException($"Session {session} has ended."));
    }

    /// <summary>Ends a session from the server's side, as when its node is killed or its connection is cut.</summary>
    public async Task KillAsync(int session)
    {
        await using var connection = new SqlConnection(_adminConnectionString);
        await connection.OpenAsync(Ct);
        await using var command = new SqlCommand(FormattableString.Invariant($"KILL {session}"), connection);
        await command.ExecuteNonQueryAsync(Ct);
    }

    /// <summary>Drops the database, ending the sessions still connected to it.</summary>
    public async ValueTask DisposeAsync()
    {
        using (var pooled = new SqlConnection(ConnectionString))
        {
            SqlConnection.ClearPool(pooled);
        }

        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await using var connection = new SqlConnection(_adminConnectionString);
                await connection.OpenAsync(CancellationToken.None);
                await using var command = new SqlCommand(
                    $"""
                    IF DB_ID(N'{Name}') IS NOT NULL
                    BEGIN
                        ALTER DATABASE [{Name}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE;
                        DROP DATABASE [{Name}];
                    END
                    """,
                    connection);
                await command.ExecuteNonQueryAsync(CancellationToken.None);
                return;
            }
            catch (SqlException exception) when (exception.Number == _databaseInUse && attempt < 10)
            {
                await Task.Delay(100, CancellationToken.None);
            }
        }
    }
}
