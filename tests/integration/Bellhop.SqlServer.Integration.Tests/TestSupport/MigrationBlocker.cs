using Microsoft.Data.SqlClient;

namespace Bellhop.SqlServer.Tests.TestSupport;

/// <summary>
/// Holds a migration part-way. It creates the empty schema, then, in a transaction it keeps open, a table named like one
/// the migration creates after several others. The migration's own <c>IF OBJECT_ID(...) IS NULL</c> check of that name
/// waits for this transaction, with everything before it done inside the migration's transaction. Disposing rolls
/// back, so the check then finds no table and the migration goes on as if nothing had been there.
/// </summary>
/// <remarks>The pre-created schema is a state the store supports: a DBA may create it to give it an owner.</remarks>
public sealed class MigrationBlocker : IAsyncDisposable
{
    public const string BlockedTable = "queues";

    private readonly TestDatabase _database;
    private readonly SqlConnection _connection;
    private readonly SqlTransaction _transaction;

    private MigrationBlocker(TestDatabase database, SqlConnection connection, SqlTransaction transaction)
    {
        _database = database;
        _connection = connection;
        _transaction = transaction;
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static async Task<MigrationBlocker> StartAsync(TestDatabase database, string schema = "bellhop")
    {
        await database.ExecuteAsync($"CREATE SCHEMA [{schema}]");
        var connection = await database.OpenAsync();
        var transaction = (SqlTransaction)await connection.BeginTransactionAsync(Ct);
        await using (var command = new SqlCommand($"CREATE TABLE [{schema}].{BlockedTable} (blocker int)", connection, transaction))
        {
            await command.ExecuteNonQueryAsync(Ct);
        }

        return new MigrationBlocker(database, connection, transaction);
    }

    /// <summary>The sessions whose request waits for this blocker's transaction.</summary>
    public Task<IReadOnlyList<int>> BlockedSessionsAsync() => _database.BlockedByAsync(_connection.ServerProcessId);

    /// <summary>Waits until a session's request waits for this blocker, and returns that session.</summary>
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
