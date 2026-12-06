using Bellhop.SqlServer.Schema;
using Bellhop.SqlServer.Storage;
using Microsoft.Data.SqlClient;

namespace Bellhop.SqlServer.Tests.Locking;

/// <summary>
/// A store transaction that sp_getapplock chooses as a deadlock's victim is run again, as one SQL Server chooses with
/// error 1205 is: sp_getapplock reports the deadlock by its result, not by that error, and the store's batch fails with an
/// error of its own that the deadlock retry knows.
/// </summary>
public sealed class AppLockDeadlockTests(SqlServerServer server)
{
    private const string _otherResource = "bellhop-test:other";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "TECH-126")]
    public async Task AStoreTransactionChosenAsTheVictimOfAnAppLockDeadlock_IsRunAgain()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var sql = new StoreSql("bellhop");
        await using var session = await db.OpenAsync();
        await using var holding = (SqlTransaction)await session.BeginTransactionAsync(Ct);
        await ExecuteAsync(session, holding, TakeLock(AppLockResource.Controls("bellhop")));
        var tookOther = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempts = 0;

        var run = store.InTransactionAsync(
            "app lock deadlock",
            async (connection, transaction) =>
            {
                if (++attempts == 1)
                {
                    // The lower priority makes this transaction the victim, rather than the test's.
                    await ExecuteAsync(connection, transaction, $"SET DEADLOCK_PRIORITY LOW; {TakeLock(_otherResource)}");
                    tookOther.SetResult();
                    await ExecuteAsync(connection, transaction, sql.TakeControlsExclusive);
                }

                return attempts;
            },
            Ct);
        await tookOther.Task.WaitAsync(Ct);
        await Polling.UntilAsync(async () => (await db.BlockedByAsync(session.ServerProcessId)).Count > 0, "the store's transaction waits for the controls lock");
        await ExecuteAsync(session, holding, TakeLock(_otherResource));

        (await run).Should().Be(2, "the transaction chosen as the deadlock's victim was run again");
        await holding.RollbackAsync(Ct);
    }

    private static string TakeLock(string resource) =>
        $"EXEC sp_getapplock @Resource = N'{resource}', @LockMode = 'Exclusive', @LockOwner = 'Transaction', @LockTimeout = -1;";

    private static async Task ExecuteAsync(SqlConnection connection, SqlTransaction transaction, string sql)
    {
        await using var command = new SqlCommand(sql, connection, transaction);
        await command.ExecuteNonQueryAsync(Ct);
    }
}
