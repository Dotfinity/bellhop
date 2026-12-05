using System.Globalization;
using Bellhop.Jobs;
using Bellhop.PostgreSql.Storage;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace Bellhop.PostgreSql.Tests.TestSupport;

/// <summary>
/// A database of its own for one test on the suite's server. Disposing it drops the database, ending any session still
/// connected to it.
/// </summary>
public sealed class TestDatabase : IAsyncDisposable
{
    private readonly NpgsqlDataSource _admin;
    private readonly NpgsqlDataSource _dataSource;
    private readonly bool _forgetsStatements;

    internal TestDatabase(string name, string connectionString, NpgsqlDataSource admin, bool forgetsStatements)
    {
        Name = name;
        ConnectionString = connectionString;
        _admin = admin;
        _forgetsStatements = forgetsStatements;
        _dataSource = NpgsqlDataSource.Create(connectionString);
    }

    public string Name { get; }

    public string ConnectionString { get; }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>A store on this database, as <c>UsePostgres</c> creates it, in the default namespace unless one is given.</summary>
    internal PostgreSqlJobStore CreateStore(
        string schema = "bellhop", ILoggerFactory? loggerFactory = null, string namespaceName = Bellhop.Storage.StoreNamespace.Default) =>
        new(ConnectionString, new PostgreSqlStoreOptions { Schema = schema }, loggerFactory ?? NullLoggerFactory.Instance, namespaceName);

    /// <summary>A store on this database with the schema migrated, for tests of the store's operations.</summary>
    internal async Task<PostgreSqlJobStore> CreateMigratedStoreAsync()
    {
        var store = CreateStore();
        await store.MigrateAsync(Ct);
        return store;
    }

    /// <summary>
    /// Moves one of a job's stored times in the default schema back by <paramref name="seconds"/>, as if that much of
    /// the store's time had passed since it was written.
    /// </summary>
    public Task MoveBackAsync(JobId job, string column, int seconds) =>
        ExecuteAsync(string.Create(
            CultureInfo.InvariantCulture,
            $"UPDATE bellhop.jobs SET {column} = {column} - interval '{seconds} seconds' WHERE id = {long.Parse(job.Value, CultureInfo.InvariantCulture)}"));

    /// <summary>A session of the test's own, outside every store.</summary>
    public async Task<NpgsqlConnection> OpenAsync() => await _dataSource.OpenConnectionAsync(Ct);

    /// <summary>Runs SQL in a session of its own, as a DBA applying a script with psql would.</summary>
    public async Task ExecuteAsync(string sql)
    {
        await using var command = _dataSource.CreateCommand(sql);
        await command.ExecuteNonQueryAsync(Ct);
    }

    /// <summary>Runs clean-up SQL, which must run also once the test has been cancelled.</summary>
    public async Task CleanUpAsync(string sql)
    {
        await using var command = _dataSource.CreateCommand(sql);
        await command.ExecuteNonQueryAsync(CancellationToken.None);
    }

    public async Task<T> ScalarAsync<T>(string sql)
    {
        await using var command = _dataSource.CreateCommand(sql);
        await using var reader = await command.ExecuteReaderAsync(Ct);
        (await reader.ReadAsync(Ct)).Should().BeTrue($"\"{sql}\" returns a row");
        return await reader.GetFieldValueAsync<T>(0, Ct);
    }

    /// <summary>The database server's clock, so a node's fake clock can start where the store's clock is.</summary>
    public Task<DateTimeOffset> NowAsync() => ScalarAsync<DateTimeOffset>("SELECT now()");

    /// <summary>Everything that defines the schema, for comparing two databases: see <see cref="SchemaSnapshot"/>.</summary>
    public async Task<IReadOnlyList<string>> SnapshotAsync(string schema = "bellhop")
    {
        await using var connection = await OpenAsync();
        return await SchemaSnapshot.ReadAsync(connection, schema, Ct);
    }

    /// <summary>The schema's column types, keyed by <c>table.column</c>: see <see cref="SchemaSnapshot.ColumnTypesAsync"/>.</summary>
    public async Task<IReadOnlyDictionary<string, string>> ColumnTypesAsync(string schema = "bellhop")
    {
        await using var connection = await OpenAsync();
        return await SchemaSnapshot.ColumnTypesAsync(connection, schema, Ct);
    }

    /// <summary>Every user object of the database that is not in <paramref name="schema"/>.</summary>
    public async Task<IReadOnlyList<string>> ObjectsOutsideAsync(string schema)
    {
        await using var connection = await OpenAsync();
        return await SchemaSnapshot.ObjectsOutsideAsync(connection, schema, Ct);
    }

    /// <summary>The sessions that hold or wait for the advisory lock with <paramref name="key"/>, from pg_locks.</summary>
    public async Task<IReadOnlyList<(int Pid, bool Granted)>> AdvisoryLockSessionsAsync(long key)
    {
        await using var command = _dataSource.CreateCommand(
            """
            SELECT pid, granted FROM pg_locks
            WHERE locktype = 'advisory' AND objsubid = 1
              AND database = (SELECT oid FROM pg_database WHERE datname = current_database())
              AND ((classid::bigint << 32) | objid::bigint) = $1
            ORDER BY granted DESC, pid
            """);
        command.Parameters.AddWithValue(key);
        var sessions = new List<(int, bool)>();
        await using var reader = await command.ExecuteReaderAsync(Ct);
        while (await reader.ReadAsync(Ct))
        {
            sessions.Add((reader.GetInt32(0), reader.GetBoolean(1)));
        }

        return sessions;
    }

    /// <summary>Ends a session from the server's side, as when its node is killed or its connection is cut.</summary>
    public async Task TerminateAsync(int pid)
    {
        await using var command = _dataSource.CreateCommand("SELECT pg_terminate_backend($1, 10000)");
        command.Parameters.AddWithValue(pid);
        (await command.ExecuteScalarAsync(Ct)).Should().Be(true, $"session {pid} is ended");
    }

    /// <summary>Drops the database, and forgets the statements pg_stat_statements counted in it.</summary>
    public async ValueTask DisposeAsync()
    {
        await _dataSource.DisposeAsync();
        uint? oid;
        await using (var read = _admin.CreateCommand($"SELECT oid FROM pg_database WHERE datname = '{Name}'"))
        {
            oid = (uint?)await read.ExecuteScalarAsync(CancellationToken.None);
        }

        await using (var drop = _admin.CreateCommand($"DROP DATABASE IF EXISTS {Name} WITH (FORCE)"))
        {
            await drop.ExecuteNonQueryAsync(CancellationToken.None);
        }

        if (_forgetsStatements && oid is { } dropped)
        {
            await using var forget = _admin.CreateCommand($"SELECT pg_stat_statements_reset(0, {dropped}, 0)");
            await forget.ExecuteNonQueryAsync(CancellationToken.None);
        }
    }
}
