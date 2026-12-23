using Bellhop.Jobs;
using Bellhop.Nodes;
using Bellhop.PostgreSql.Storage;
using Bellhop.Scheduling;
using Bellhop.Storage.Conformance.Checks;
using Bellhop.Storage;
using Microsoft.Extensions.DependencyInjection;
using static Bellhop.PostgreSql.Tests.TestSupport.PostgresOccurrences;

namespace Bellhop.PostgreSql.Tests.Recurring;

/// <summary>
/// What PostgreSQL's own machinery adds to <see cref="Bellhop.Storage.Conformance.Recurring.OccurrenceConformance"/>: an
/// occurrence and its job are written by one transaction, a decision waits for a row lock another session holds, and a
/// return from Unroutable racing a decision leaves one active job.
/// </summary>
public sealed class OccurrenceStoreTests(PostgresServer server)
{
    private const string _name = "sync-crm";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "REQ-221")]
    [Trait("Req", "TECH-31")]
    public async Task AStartedOccurrenceAndItsJob_AreWrittenByOneTransaction()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var occurrences = new PostgresOccurrences(db, store);

        var decision = await occurrences.CreateAsync(_name, OverlapPolicy.Skip);

        (await db.ScalarAsync<bool>(FormattableString.Invariant(
            $"SELECT (SELECT xmin FROM bellhop.jobs WHERE id = {PostgresJobs.Number(decision.Job!.Id)}) = (SELECT xmin FROM bellhop.recurring_occurrences WHERE id = {decision.Occurrence.Id})")))
            .Should().BeTrue("one transaction wrote both rows");
    }

    [Fact]
    [Trait("Req", "REQ-233")]
    [Trait("Req", "REQ-219")]
    [Trait("Req", "REQ-226")]
    public async Task TheManager_AddsAQueue3RunAll5Job_AndTriggersItNow_OnTheStore()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        await using var node = await JobNode.StartAsync(store, clock: await db.NowAsync());
        var manager = node.Host.Services.GetRequiredService<IRecurringJobManager>();

        await manager.AddAsync<PlainJob>(
            _name, "0 * * * *", options: new RecurringJobOptions
            {
                OverlapPolicy = OverlapPolicy.Queue, MaxQueuedOccurrences = 3, MisfirePolicy = MisfirePolicy.RunAll, MaxRunAllOccurrences = 5,
            }, ct: Ct);
        var first = await manager.TriggerAsync(_name, ct: Ct);
        var second = await manager.TriggerAsync(_name, ct: Ct);

        var stored = (await store.GetRecurringJobsAsync(Ct)).Single();
        (stored.MaxQueuedOccurrences, stored.MaxRunAllOccurrences).Should().Be((3, 5));
        (first.State, second.State).Should().Be((RecurringOccurrenceState.Started, RecurringOccurrenceState.Waiting), "the first job is still enqueued");
        (await store.AllOccurrencesAsync(_name, Ct)).Select(o => o.Id).Should().Equal(first.Id, second.Id);
        node.Logged("RecurringManagementFailed").Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "REQ-239")]
    [Trait("Req", "REQ-222")]
    [Trait("Req", "REQ-240")]
    public async Task ADecision_WaitsForAnEarlierJobAnotherSessionIsChanging_AndDecidesOnWhatTheChangeLeft()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        var occurrences = new PostgresOccurrences(db, store);
        var earlier = await occurrences.StartedAsync(_name, OverlapPolicy.Skip, JobState.Unroutable);
        await using var session = await db.OpenAsync();
        await using var returning = await session.BeginTransactionAsync(Ct);
        await using (var command = new Npgsql.NpgsqlCommand($"SELECT id FROM bellhop.jobs WHERE id = {PostgresJobs.Number(earlier)} FOR UPDATE", session, returning))
        {
            await command.ExecuteNonQueryAsync(Ct);
        }

        var decision = Task.Run(() => store.CreateOccurrenceAsync(Occurrence(_name, OverlapPolicy.Skip), Trigger, Ct), Ct);
        await Polling.UntilAsync(
            async () => await db.ScalarAsync<long>(
                "SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock'") > 0,
            "the decision waits for the earlier job's row lock");

        // As a heartbeat's return from Unroutable does it, on the session that holds the lock.
        await using (var command = new Npgsql.NpgsqlCommand(
            $"UPDATE bellhop.jobs SET state = {(int)JobState.Enqueued}, enqueued_at = now(), enqueue_order = nextval('bellhop.enqueue_order') WHERE id = {PostgresJobs.Number(earlier)}",
            session,
            returning))
        {
            await command.ExecuteNonQueryAsync(Ct);
        }

        decision.IsCompleted.Should().BeFalse();
        await returning.CommitAsync(Ct);
        var decided = await decision;

        (decided.Occurrence.State, decided.Occurrence.SkipReason, decided.Job, decided.Cancellations.Count).Should().Be(
            (RecurringOccurrenceState.Skipped, (RecurringOccurrenceSkipReason?)RecurringOccurrenceSkipReason.Overlap, (JobInfo?)null, 0),
            "the earlier job was enqueued again, so it is in the way and nothing supersedes it");
        (await occurrences.JobAsync(earlier)).State.Should().Be(JobState.Enqueued);
        (await ActiveJobsAsync(db, _name)).Should().Be(1);
    }

    [Fact]
    [Trait("Req", "REQ-239")]
    [Trait("Req", "REQ-240")]
    [Trait("Req", "REQ-222")]
    [Trait("Req", "INV-205")]
    public async Task AReturnFromUnroutableRacingASkipDecisionOnAnotherNode_LeavesOneActiveJobOfTheName()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        await using var other = await db.CreateMigratedStoreAsync();
        var occurrences = new PostgresOccurrences(db, store);
        for (var round = 0; round < 25; round++)
        {
            var name = $"sync-{round}";
            var earlier = await occurrences.StartedAsync(name, OverlapPolicy.Skip, JobState.Unroutable);
            var heartbeat = new NodeHeartbeat($"late-worker-{round}", ["PlainJob"]);
            await store.RecordHeartbeatAsync(heartbeat, Ct);
            using var barrier = new Barrier(2);

            var returned = Task.Run(() => { barrier.SignalAndWait(Ct); return store.ReturnUnroutableJobsAsync(heartbeat, 100, Ct); }, Ct);
            var decided = Task.Run(() => { barrier.SignalAndWait(Ct); return other.CreateOccurrenceAsync(Occurrence(name, OverlapPolicy.Skip), Trigger, Ct); }, Ct);
            var (back, decision) = (await returned, await decided);

            (await ActiveJobsAsync(db, name)).Should().Be(1, $"round {round}: the earlier job came back and the occurrence was skipped, or it started and superseded the earlier one");
            if (decision.Occurrence.State == RecurringOccurrenceState.Started)
            {
                back.Should().NotContain(earlier, $"round {round}: a superseded job never comes back");
                (await occurrences.JobAsync(earlier)).State.Should().Be(JobState.Cancelled, $"round {round}");
            }
            else
            {
                back.Should().Contain(earlier, $"round {round}");
                decision.Occurrence.SkipReason.Should().Be(RecurringOccurrenceSkipReason.Overlap, $"round {round}");
            }
        }
    }

    private static Task<long> ActiveJobsAsync(TestDatabase db, string queue) =>
        db.ScalarAsync<long>($"SELECT count(*) FROM bellhop.jobs WHERE queue = '{queue}' AND state IN (0, 1, 2, 4, 7, 8)");
}
