using Npgsql;

namespace Bellhop.PostgreSql.Tests.TestSupport;

/// <summary>
/// Holds a migration part-way. It creates the empty schema, then, in a transaction it keeps open, a table named like one
/// the migration creates after several others. The migration's own <c>CREATE TABLE IF NOT EXISTS</c> of that name waits
/// for this transaction, with everything before it done inside the migration's transaction. Disposing rolls back, so
/// the migration goes on as if nothing had been there.
/// </summary>
/// <remarks>The pre-created schema is a state the store supports: a DBA may create it to give it an owner.</remarks>
public sealed class MigrationBlocker : IAsyncDisposable
{
    public const string BlockedTable = "queues";

    private readonly TestDatabase _database;
    private readonly NpgsqlConnection _connection;
    private readonly NpgsqlTransaction _transaction;

    private MigrationBlocker(TestDatabase database, NpgsqlConnection connection, NpgsqlTransaction transaction)
    {
        _database = database;
        _connection = connection;
        _transaction = transaction;
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static async Task<MigrationBlocker> StartAsync(TestDatabase database, string schema = "bellhop")
    {
        await database.ExecuteAsync($"CREATE SCHEMA \"{schema}\"");
        var connection = await database.OpenAsync();
        var transaction = await connection.BeginTransactionAsync(Ct);
        await using (var command = new NpgsqlCommand($"CREATE TABLE \"{schema}\".{BlockedTable} (blocker integer)", connection, transaction))
        {
            await command.ExecuteNonQueryAsync(Ct);
        }

        return new MigrationBlocker(database, connection, transaction);
    }

    /// <summary>The sessions whose statement waits for this blocker's transaction, from pg_locks.</summary>
    public async Task<IReadOnlyList<int>> BlockedSessionsAsync()
    {
        await using var connection = await _database.OpenAsync();
        await using var command = new NpgsqlCommand("SELECT pid FROM pg_stat_activity WHERE $1 = ANY (pg_blocking_pids(pid)) ORDER BY pid", connection);
        command.Parameters.AddWithValue(_connection.ProcessID);
        var pids = new List<int>();
        await using var reader = await command.ExecuteReaderAsync(Ct);
        while (await reader.ReadAsync(Ct))
        {
            pids.Add(reader.GetInt32(0));
        }

        return pids;
    }

    /// <summary>Waits until a session's statement waits for this blocker, and returns that session.</summary>
    public async Task<int> WaitForBlockedSessionAsync()
    {
        IReadOnlyList<int> blocked = [];
        await Polling.UntilAsync(async () => (blocked = await BlockedSessionsAsync()).Count > 0, "a migration waits part-way");
        return blocked[0];
    }

    public async ValueTask DisposeAsync()
    {
        // Disposing the open transaction rolls it back.
        await _transaction.DisposeAsync();
        await _connection.DisposeAsync();
    }
}
