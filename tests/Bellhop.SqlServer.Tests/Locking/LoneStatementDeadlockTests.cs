using System.Globalization;
using Bellhop.Scheduling;
using Bellhop.Storage;
using Microsoft.Extensions.Logging;

namespace Bellhop.SqlServer.Tests.Locking;

/// <summary>
/// A read, or a write of one statement, that the store sends outside a transaction of its own is run again when SQL
/// Server chooses it as a deadlock's victim, as a store transaction is: with READ_COMMITTED_SNAPSHOT off a plain read takes
/// shared locks, so it can be one. Each deadlock here is made by a session of the test, at a higher deadlock priority:
/// it holds a row the store's statement waits for, then asks for the whole table, whose intent lock that statement holds.
/// </summary>
public sealed class LoneStatementDeadlockTests(SqlServerServer server)
{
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
        var started = await DeadlockVictim.OnceAsync(
            db,
            $"INSERT INTO bellhop.recurring_occurrences (name, state, scheduled_for) VALUES (N'nightly', {(int)RecurringOccurrenceState.Waiting}, SYSUTCDATETIME());",
            WholeTable("recurring_occurrences"),
            () => store.StartWaitingOccurrencesAsync(10, "node-b", Ct));

        started.Should().ContainSingle().Which.Occurrence.Id.Should().Be(waiting.Occurrence.Id);
        DeadlockVictim.Retried(logs).Should().Equal(["waiting occurrence names read"]);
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
        var job = await DeadlockVictim.OnceAsync(
            db,
            $"UPDATE bellhop.jobs SET priority = priority + 1 WHERE id = {long.Parse(id.Value, CultureInfo.InvariantCulture)};",
            WholeTable("jobs"),
            () => store.GetJobAsync(id, Ct));

        job.Should().NotBeNull();
        job!.Priority.Should().Be(3, "the session's change was rolled back before the read ran again");
        DeadlockVictim.Retried(logs).Should().Equal(["job read"]);
    }

    // Granted only once the waiting statement, which holds the table's intent lock, has been rolled back.
    private static string WholeTable(string table) => $"SELECT COUNT(*) FROM bellhop.{table} WITH (TABLOCKX, HOLDLOCK);";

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
}
