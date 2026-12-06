using Microsoft.Data.SqlClient;

namespace Bellhop.SqlServer.Tests.TestSupport;

/// <summary>
/// Makes a store call a deadlock's victim once, with a session of the test at a higher deadlock priority: the session
/// takes a lock the call's statement then waits for, and asks for one that waiting statement holds, so SQL Server must
/// end one of the two and ends the call's. Each step waits for what the server reports, never for a time.
/// </summary>
internal static class DeadlockVictim
{
    private const int _deadlockRetried = 4101;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>
    /// Runs <paramref name="hold"/> in the session, starts the call, and once its statement waits for the session runs
    /// <paramref name="contend"/>, which is granted only after SQL Server has ended the deadlock. The session rolls back
    /// once the call, run again, waits for it, and the call's result is returned.
    /// </summary>
    public static async Task<T> OnceAsync<T>(TestDatabase db, string hold, string contend, Func<Task<T>> call)
    {
        await using var session = await db.OpenAsync();
        await using var holding = (SqlTransaction)await session.BeginTransactionAsync(Ct);
        await ExecuteAsync(session, holding, $"SET DEADLOCK_PRIORITY HIGH; {hold}");
        var run = call();
        var holder = session.ServerProcessId;
        await Polling.UntilAsync(
            async () => await EndedAsync(run, "before it waited for the session") || (await db.BlockedByAsync(holder)).Count > 0,
            "the call's statement waits for the session");

        await ExecuteAsync(session, holding, contend);
        await Polling.UntilAsync(
            async () => await EndedAsync(run, "after it was the deadlock's victim") || (await db.BlockedByAsync(holder)).Count > 0,
            "the call, run again, waits for the session");

        await holding.RollbackAsync(Ct);
        return await run;
    }

    /// <summary>The operations whose deadlock retries the store logged (event 4101), in order.</summary>
    public static List<string> Retried(CapturingLoggerProvider logs) =>
        [.. logs.Entries.Where(e => e.EventId.Id == _deadlockRetried).Select(e => (string)e.Value("Operation")!)];

    // A call that ended while the session still holds its locks did not wait as the test needs: say how it ended.
    private static async Task<bool> EndedAsync(Task run, string when)
    {
        if (!run.IsCompleted)
        {
            return false;
        }

        try
        {
            await run;
        }
        catch (Exception exception)
        {
            throw new InvalidOperationException($"The call failed {when}.", exception);
        }

        throw new InvalidOperationException($"The call succeeded {when}.");
    }

    private static async Task ExecuteAsync(SqlConnection connection, SqlTransaction transaction, string sql)
    {
        await using var command = new SqlCommand(sql, connection, transaction);
        command.CommandTimeout = 60;
        await command.ExecuteNonQueryAsync(Ct);
    }
}
