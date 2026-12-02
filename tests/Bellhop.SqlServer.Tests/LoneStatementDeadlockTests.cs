using Bellhop.Scheduling;
using Bellhop.Storage;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;

namespace Bellhop.SqlServer.Tests;

/// <summary>
/// A read, or a write of one statement, that the store sends outside a transaction of its own is run again when SQL
/// Server chooses it as a deadlock's victim, as a store transaction is: with READ_COMMITTED_SNAPSHOT off a plain read takes
/// shared locks, so it can be one. Each deadlock here is made by a session of the test, at a higher deadlock priority:
/// it holds a row the store's statement waits for, then asks for the whole table, whose intent lock that statement holds.
/// </summary>
public sealed class LoneStatementDeadlockTests(SqlServerServer server)
{
    private const int DeadlockRetried = 4101;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "TECH-40")]
    public async Task StartingWaitingOccurrences_WhoseNamesReadIsADeadlocksVictim_ReadsThemAgainAndStartsThem()
    {
        await using var db = await server.CreateDatabaseAsync();
        var logs = new CapturingLoggerProvider();
        using var loggers = new LoggerFactory([logs]);
        await using var store = db.CreateStore(loggerFactory: loggers);
        await store.MigrateAsync(Ct);
        await store.AddRecurringJobAsync(Recurring("nightly"), Ct);
        var first = await store.CreateOccurrenceAsync(Occurrence("nightly"), "trigger", Ct);
        var waiting = await store.CreateOccurrenceAsync(Occurrence("nightly"), "trigger", Ct);
        waiting.Occurrence.State.Should().Be(RecurringOccurrenceState.Waiting, "the first occurrence's job is in its way");
        await store.CancelJobAsync(first.Job!.Id, "operator", Ct);

        // An occurrence the session is adding: the read of the names waits for its key in the index of waiting occurrences.
        var started = await DeadlockOnceAsync(
            db,
            $"INSERT INTO bellhop.recurring_occurrences (name, state, scheduled_for) VALUES (N'nightly', {(int)RecurringOccurrenceState.Waiting}, SYSUTCDATETIME());",
            "recurring_occurrences",
            () => store.StartWaitingOccurrencesAsync(10, "node-b", Ct));

        started.Should().ContainSingle().Which.Occurrence.Id.Should().Be(waiting.Occurrence.Id);
        Retried(logs).Should().Equal(["waiting occurrence names read"]);
    }

    [Fact]
    [Trait("Req", "TECH-40")]
    public async Task AJobReadChosenAsADeadlocksVictim_IsReadAgain()
    {
        await using var db = await server.CreateDatabaseAsync();
        var logs = new CapturingLoggerProvider();
        using var loggers = new LoggerFactory([logs]);
        await using var store = db.CreateStore(loggerFactory: loggers);
        await store.MigrateAsync(Ct);
        var id = (await store.CreateJobAsync(new NewJob("PlainJob", "{}", "default", priority: 3), "client", Ct)).JobId;

        // The job's row, which the read waits for once its committed transitions show the job is there.
        var job = await DeadlockOnceAsync(
            db,
            $"UPDATE bellhop.jobs SET priority = priority + 1 WHERE id = {long.Parse(id.Value, System.Globalization.CultureInfo.InvariantCulture)};",
            "jobs",
            () => store.GetJobAsync(id, Ct));

        job.Should().NotBeNull();
        job!.Priority.Should().Be(3, "the session's change was rolled back before the read ran again");
        Retried(logs).Should().Equal(["job read"]);
    }

    /// <summary>
    /// Makes the store's call a deadlock's victim once: a session takes <paramref name="holdRow"/>'s lock, the call's
    /// statement waits for it, and the session, at a higher deadlock priority, then asks for <paramref name="table"/>
    /// whole, which the waiting statement's intent lock keeps from it. The session rolls back once the statement, run
    /// again, waits for it, and the call's result is returned.
    /// </summary>
    private static async Task<T> DeadlockOnceAsync<T>(TestDatabase db, string holdRow, string table, Func<Task<T>> call)
    {
        await using var session = await db.OpenAsync();
        await using var holding = (SqlTransaction)await session.BeginTransactionAsync(Ct);
        await ExecuteAsync(session, holding, $"SET DEADLOCK_PRIORITY HIGH; {holdRow}");
        var run = call();
        var holder = session.ServerProcessId;
        await Polling.UntilAsync(
            async () => await EndedAsync(run, "before it waited for the session") || (await db.BlockedByAsync(holder)).Count > 0,
            "the call's statement waits for the session's row");

        // Granted only once SQL Server has ended the deadlock, by rolling back the call's statement.
        await ExecuteAsync(session, holding, $"SELECT COUNT(*) FROM bellhop.{table} WITH (TABLOCKX, HOLDLOCK);");
        await Polling.UntilAsync(
            async () => await EndedAsync(run, "after its statement was the deadlock's victim") || (await db.BlockedByAsync(holder)).Count > 0,
            "the call's statement, run again, waits for the session's table");

        await holding.RollbackAsync(Ct);
        return await run;
    }

    // A call that ended while the test still holds its locks did not wait as the test needs: say how it ended.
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

    private static List<string> Retried(CapturingLoggerProvider logs) =>
        [.. logs.Entries.Where(e => e.EventId.Id == DeadlockRetried).Select(e => (string)e.Value("Operation")!)];

    private static RecurringJobRecord Recurring(string name) => new()
    {
        Name = name,
        Origin = RecurringJobOrigin.Runtime,
        State = RecurringJobState.Active,
        JobName = "PlainJob",
        Schedule = "0 * * * *",
        OverlapPolicy = OverlapPolicy.Queue,
        MaxQueuedOccurrences = 1,
        NextRunAt = new DateTimeOffset(2099, 1, 1, 0, 0, 0, TimeSpan.Zero),
    };

    private static NewOccurrence Occurrence(string name) => new(name, new NewJob("PlainJob", "{}", name), OverlapPolicy.Queue, 1);

    private static async Task ExecuteAsync(SqlConnection connection, SqlTransaction transaction, string sql)
    {
        await using var command = new SqlCommand(sql, connection, transaction);
        command.CommandTimeout = 60;
        await command.ExecuteNonQueryAsync(Ct);
    }
}
