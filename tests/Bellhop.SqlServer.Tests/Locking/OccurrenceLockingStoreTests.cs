using Bellhop.Scheduling;
using Bellhop.Storage;
using Microsoft.Data.SqlClient;

namespace Bellhop.SqlServer.Tests.Locking;

/// <summary>
/// The read of the names with waiting occurrences finds them, and their namespace, in the filtered index of the waiting
/// occurrences alone, so with READ_COMMITTED_SNAPSHOT off it never waits for a row another session is writing outside the
/// store's namespace. A read that looked up each row would wait there, holding that index's key, which is how a writer
/// of the row that then needs the key deadlocks with it.
/// </summary>
public sealed class OccurrenceLockingStoreTests(SqlServerServer server)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "TECH-40")]
    public async Task StartingWaitingOccurrences_WaitsForNoWriteOfAnotherNamespacesWaitingOccurrence()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var other = store.ForNamespace("other");
        await other.AddRecurringJobAsync(Recurring("weekly"), Ct);
        await other.CreateOccurrenceAsync(Occurrence("weekly"), "trigger", Ct);
        var waiting = await other.CreateOccurrenceAsync(Occurrence("weekly"), "trigger", Ct);
        waiting.Occurrence.State.Should().Be(RecurringOccurrenceState.Waiting, "the first occurrence's job is in its way");

        await using var session = await db.OpenAsync();
        await using var writing = (SqlTransaction)await session.BeginTransactionAsync(Ct);
        await using (var command = new SqlCommand(
            $"UPDATE bellhop.recurring_occurrences SET scheduled_for = DATEADD(minute, 1, scheduled_for) WHERE id = {waiting.Occurrence.Id};",
            session,
            writing))
        {
            await command.ExecuteNonQueryAsync(Ct);
        }

        var run = store.StartWaitingOccurrencesAsync(10, "node-b", Ct);
        var holder = session.ServerProcessId;
        await Polling.UntilAsync(
            async () => run.IsCompleted || (await db.BlockedByAsync(holder)).Count > 0,
            "the start ends or waits for the other namespace's occurrence");

        run.IsCompleted.Should().BeTrue("the names read needs no row of another namespace's waiting occurrence");
        (await run).Should().BeEmpty();
        await writing.RollbackAsync(Ct);
    }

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
