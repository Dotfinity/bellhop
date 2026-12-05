using Bellhop.Jobs;
using Bellhop.Scheduling;
using Bellhop.SqlServer.Storage;
using Bellhop.Storage;
using Bellhop.Storage.Conformance.Checks;
using Microsoft.Extensions.Logging;

namespace Bellhop.SqlServer.Tests.Locking;

/// <summary>
/// The writes a worker makes at once when the handlers of several of its jobs end together, beside its lease recovery
/// and a recurring trigger, on a durable database with READ_COMMITTED_SNAPSHOT off, SQL Server's default: none is chosen
/// as a deadlock's victim. The success of an occurrence's job and the trigger of its recurring job took their locks in
/// opposite orders: the success locked its job and then read the recurring job, the trigger locked the recurring job and
/// then the open occurrences' jobs, finding them by a lookup that held the open occurrences' index key while it waited.
/// Each crossing is made here by a session of the test standing in for one side, at a higher deadlock priority.
/// </summary>
public sealed class SuccessBurstDeadlockTests(SqlServerServer server)
{
    private const string Node = "worker-1";
    private const string Recurring = "tick";
    private const int Successes = 6;
    private const int Rounds = 40;

    private static readonly TimeSpan Lease = TimeSpan.FromMinutes(10);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "TECH-40")]
    [Trait("Req", "TECH-105")]
    public async Task JobsOfOneNodeSucceededTogether_BesideLeaseRecoveryAndARecurringTrigger_AreNeverADeadlocksVictim()
    {
        await using var db = await server.CreateDatabaseAsync(durable: true);
        var logs = new CapturingLoggerProvider();
        using var loggers = new LoggerFactory([logs]);
        await using var store = db.CreateStore(loggerFactory: loggers);
        await store.MigrateAsync(Ct);
        var now = await db.NowAsync();
        (await store.AddRecurringJobAsync(RecurringTriggerChecks.Hourly(Recurring, now.AddHours(-1)), Ct)).Should().BeTrue();
        var claim = new JobClaim(Node, ["default", "recurring"], ["PlainJob"], Lease);

        for (var round = 0; round < Rounds; round++)
        {
            for (var i = 0; i < Successes; i++)
            {
                await store.CreateJobAsync(new NewJob("PlainJob", "{}", "default"), "client", Ct);
            }

            // From the second round on, the previous round's occurrence job is among the jobs the node claimed.
            var claimed = new List<ClaimedJob>();
            while (await store.ClaimJobAsync(claim, Ct) is { } next)
            {
                claimed.Add(next);
            }

            // Each trigger moves the next run a second on, so the job stays due by the store's clock for every round.
            var due = (await store.GetRecurringJobsAsync(Ct)).Single(j => j.Name == Recurring);
            var trigger = RecurringJobWrite.Trigger(
                due, due.NextRunAt!.Value.AddSeconds(1), landsBefore: null, [RecurringTriggerChecks.Occurrence(due, due.NextRunAt)], missed: null);

            var results = await RaceGate.RunAsync<object?>(
                claimed.Count + 2,
                async c =>
                {
                    if (c < claimed.Count)
                    {
                        return await store.MarkJobSucceededAsync(claimed[c].Job.Id, claimed[c].LeaseToken, Node, parameters: null, Ct);
                    }

                    return c == claimed.Count
                        ? await store.RecoverExpiredLeasesAsync(100, Node, Ct)
                        : await store.WriteRecurringJobAsync(trigger, Node, Ct);
                });

            claimed.Should().HaveCount(round == 0 ? Successes : Successes + 1, "round {0}: the previous trigger's occurrence job is among them", round);
            results.Take(claimed.Count).Should().OnlyContain(r => r != null, "round {0}: every success was marked", round);
            results[^1].Should().NotBeNull("round {0}: the trigger landed and started an occurrence", round);
            DeadlockVictim.Retried(logs).Should().BeEmpty("round {0}: no write of the burst was chosen as a deadlock's victim", round);
        }
    }

    [Fact]
    [Trait("Req", "TECH-40")]
    [Trait("Req", "TECH-105")]
    public async Task TheSuccessOfAnOccurrencesJob_WaitsForATriggerHoldingItsRecurringJob_BeforeItLocksTheJob()
    {
        await using var db = await server.CreateDatabaseAsync();
        var logs = new CapturingLoggerProvider();
        using var loggers = new LoggerFactory([logs]);
        await using var store = db.CreateStore(loggerFactory: loggers);
        await store.MigrateAsync(Ct);
        var running = await RunningOccurrenceJobAsync(store);

        // The session is the trigger: it has written the recurring job, and then locks the jobs of its open occurrences.
        var marked = await DeadlockVictim.OnceAsync(
            db,
            $"UPDATE bellhop.recurring_jobs SET payload = payload WHERE name = N'{Recurring}';",
            $"SELECT COUNT(*) FROM bellhop.jobs WITH (UPDLOCK, ROWLOCK) WHERE id = {running.Job.Id.Value};",
            () => store.MarkJobSucceededAsync(running.Job.Id, running.LeaseToken, Node, parameters: null, Ct));

        marked.Should().NotBeNull();
        DeadlockVictim.Retried(logs).Should().BeEmpty("the success waited for the recurring job before it locked its own");
        (await store.GetJobAsync(running.Job.Id, Ct))!.State.Should().Be(JobState.Succeeded);
    }

    [Fact]
    [Trait("Req", "TECH-40")]
    [Trait("Req", "TECH-105")]
    public async Task ATriggerFindingTheOpenOccurrences_HoldsNoIndexKeyWhileItWaitsForAJobBeingFinished()
    {
        await using var db = await server.CreateDatabaseAsync();
        var logs = new CapturingLoggerProvider();
        using var loggers = new LoggerFactory([logs]);
        await using var store = db.CreateStore(loggerFactory: loggers);
        await store.MigrateAsync(Ct);
        // Jobs enough that a read of the jobs' rows seeks, as on a store in use, rather than scanning a few pages.
        for (var i = 0; i < 5; i++)
        {
            await store.CreateJobsAsync([.. Enumerable.Range(0, 1000).Select(_ => new NewJob("PlainJob", "{}", "default"))], "client", Ct);
        }

        var running = await RunningOccurrenceJobAsync(store);

        // The session is the job's success: it has locked the job's row, and then moves the job out of the open
        // occurrences' index, which needs that index's key.
        var decision = await DeadlockVictim.OnceAsync(
            db,
            $"UPDATE bellhop.jobs SET progress_message = N'finishing' WHERE id = {running.Job.Id.Value};",
            $"UPDATE bellhop.jobs SET state = {(int)JobState.Succeeded} WHERE id = {running.Job.Id.Value};",
            () => store.CreateOccurrenceAsync(Occurrence(), Node, Ct));

        decision.Should().NotBeNull();
        DeadlockVictim.Retried(logs).Should().BeEmpty("the trigger read the index alone, and waited for the job holding nothing the success needs");
    }

    private static NewOccurrence Occurrence() => new(Recurring, new NewJob("PlainJob", "{}", "recurring"), OverlapPolicy.Skip, 1);

    // An occurrence of the recurring job started, and its job claimed by the node, so it is processing. An earlier
    // occurrence's job succeeded first: only an outcome replacing the name's last one reads the recurring job.
    private static async Task<ClaimedJob> RunningOccurrenceJobAsync(SqlServerJobStore store)
    {
        var job = RecurringTriggerChecks.Hourly(Recurring, new DateTimeOffset(2099, 1, 1, 0, 0, 0, TimeSpan.Zero), OverlapPolicy.Skip);
        (await store.AddRecurringJobAsync(job, Ct)).Should().BeTrue();
        var earlier = await StartAsync(store);
        (await store.MarkJobSucceededAsync(earlier.Job.Id, earlier.LeaseToken, Node, parameters: null, Ct)).Should().NotBeNull();
        return await StartAsync(store);
    }

    private static async Task<ClaimedJob> StartAsync(SqlServerJobStore store)
    {
        (await store.CreateOccurrenceAsync(Occurrence(), "trigger", Ct)).Job.Should().NotBeNull();
        var claimed = await store.ClaimJobAsync(new JobClaim(Node, ["recurring"], ["PlainJob"], Lease), Ct);
        claimed.Should().NotBeNull();
        return claimed!;
    }
}
