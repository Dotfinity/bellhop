using System.Data;
using System.Globalization;
using Bellhop.Jobs;
using Bellhop.Scheduling;
using Bellhop.SqlServer.Storage;
using Bellhop.Storage;
using Bellhop.Storage.Conformance.Checks;
using Microsoft.Data.SqlClient;

namespace Bellhop.SqlServer.Tests.Locking;

/// <summary>
/// A node stalled inside its success write, as by a long GC pause or a frozen VM, keeps that transaction's locks until it
/// wakes. On a durable database with READ_COMMITTED_SNAPSHOT off, SQL Server's defaults, the other nodes' lease recovery,
/// claims, recurring triggers, retention and successes still finish without waiting for it: only the stalled job's own
/// rows wait. A session of the test holds the store's own success statement open for an occurrence's job. Every pass
/// runs once before the stalled node's jobs are stored, as a node's passes do from its start, so their plans are those
/// made on small tables: those scanned the jobs and job_transitions tables and waited on the stalled rows.
/// </summary>
public sealed class StalledSuccessWriteTests(SqlServerServer server)
{
    private const string _stalledNode = "worker-3";
    private const string _otherNode = "worker-1";
    private const string _tick = "tick";
    private const string _other = "other";
    private const string _skipper = "skipper";

    // The stalled job's queue, which has a concurrency limit.
    private const string _limited = "recurring";

    private static readonly TimeSpan _lease = TimeSpan.FromMinutes(10);

    // A claim with a LongRunning limit, so it counts the node's own long-running jobs too.
    private static readonly JobClaim _longRunningClaim = new(_otherNode, ["default"], ["PlainJob"], _lease, longRunningLimit: 5);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static TheoryData<string> Passes =>
        ["lease recovery", "claim", "limited claim", "trigger", "retention", "batch retention", "promotion", "unroutable", "success"];

    [Theory]
    [MemberData(nameof(Passes))]
    [Trait("Req", "TECH-40")]
    [Trait("Req", "SCN-102")]
    [Trait("Req", "SCN-117")]
    public async Task ANodeStalledInsideItsSuccessWrite_HoldsUpNoOtherNodesPass(string pass)
    {
        await using var db = await server.CreateDatabaseAsync(durable: true);
        await using var stalled = db.CreateStore(applicationName: _stalledNode);
        await stalled.MigrateAsync(Ct);
        await using var other = db.CreateStore(applicationName: _otherNode);
        var scene = await SetUpAsync(db, stalled, other);

        await using var session = await db.OpenAsync();
        await using var holding = (SqlTransaction)await session.BeginTransactionAsync(Ct);
        await HoldSuccessAsync(session, holding, scene.Stalled);

        var run = RunAsync(other, pass, scene);
        var holder = session.ServerProcessId;
        await Polling.UntilAsync(
            async () => run.IsCompleted || (await db.BlockedByAsync(holder)).Count > 0,
            $"the {pass} ends or waits for the stalled success");
        var finished = run.IsCompleted;
        await holding.RollbackAsync(Ct);

        finished.Should().BeTrue($"the {pass} needs no row the stalled success holds");
        await run;
        if (pass == "lease recovery")
        {
            // The stalled job was passed over, not lost: once its node gives up the write, the next pass takes it back,
            // and the job taken back before is not taken twice.
            (await other.RecoverExpiredLeasesAsync(100, _otherNode, Ct)).Select(j => j.Id).Should().Equal(scene.Stalled.Job.Id);
        }
    }

    private static async Task RunAsync(SqlServerJobStore other, string pass, Scene scene)
    {
        switch (pass)
        {
            case "lease recovery":
                (await other.RecoverExpiredLeasesAsync(100, _otherNode, Ct)).Select(j => j.Id).Should()
                    .Equal([scene.Expired], "the expired job is taken back, and the stalled one is left for a later pass");
                break;
            case "claim":
                (await other.ClaimJobAsync(_longRunningClaim, Ct))!.Job.Id.Should().Be(scene.Waiting);
                break;
            case "limited claim":
                (await other.ClaimJobAsync(new JobClaim(_otherNode, [_limited], ["PlainJob"], _lease), Ct))!.Job.Id.Should()
                    .Be(scene.WaitingLimited, "the job whose success is being written no longer counts against the limit of one");
                break;
            case "trigger":
                (await TriggerAsync(other, _other)).Occurrence.State.Should().Be(RecurringOccurrenceState.Started);
                (await TriggerAsync(other, _skipper)).Occurrence.State.Should().Be(RecurringOccurrenceState.Skipped, "its own occurrence's job is still active");
                break;
            case "retention":
                (await RemoveAsync(other)).Jobs.Select(j => j.Id).Should().Contain(scene.Finished);
                break;
            case "batch retention":
                (await RemoveBatchesAsync(other)).Select(b => b.Batch.Id).Should().Equal(scene.Batch);
                break;
            case "promotion":
                (await other.PromoteDueJobsAsync(100, TimeSpan.FromSeconds(5), _otherNode, Ct)).Promoted.Should().Equal(scene.Due);
                break;
            case "unroutable":
                (await MarkUnroutableAsync(other)).Select(j => j.Id).Should().Contain(scene.Waiting, "no node routes its name");
                break;
            default:
                var claimed = (await other.ClaimJobAsync(new JobClaim(_otherNode, ["default"], ["PlainJob"], _lease), Ct))!;
                (await other.MarkJobSucceededAsync(claimed.Job.Id, claimed.LeaseToken, _otherNode, parameters: null, null, Ct)).Should().NotBeNull();
                break;
        }
    }

    private sealed record Scene(ClaimedJob Stalled, JobId Expired, JobId Waiting, JobId WaitingLimited, JobId Finished, string Batch, JobId Due);

    // The recurring jobs, then every pass once before the stalled node's jobs are stored; then the stalled node's jobs: an earlier occurrence's
    // job succeeded, so the stalled success replaces the name's outcome, and the one whose success stalls; a finished job
    // and a finished batch for retention; one whose lease has ended, for recovery; one waiting in each queue for claims;
    // and a scheduled one that has come due.
    private static async Task<Scene> SetUpAsync(TestDatabase db, SqlServerJobStore stalled, SqlServerJobStore other)
    {
        var now = await db.NowAsync();
        var tick = RecurringTriggerChecks.Hourly(_tick, now.AddHours(-3), OverlapPolicy.Skip);
        (await stalled.AddRecurringJobAsync(tick, Ct)).Should().BeTrue();
        (await stalled.AddRecurringJobAsync(RecurringTriggerChecks.Hourly(_other, now.AddHours(-3)), Ct)).Should().BeTrue();
        (await stalled.AddRecurringJobAsync(RecurringTriggerChecks.Hourly(_skipper, now.AddHours(-3), OverlapPolicy.Skip), Ct)).Should().BeTrue();
        (await stalled.CreateOccurrenceAsync(Occurrence(_skipper, OverlapPolicy.Skip, now.AddHours(-4)), "trigger", Ct)).Job.Should().NotBeNull();
        (await stalled.SetQueueConcurrencyLimitAsync(_limited, 1, Ct)).Should().BeTrue();

        await other.RecoverExpiredLeasesAsync(100, _otherNode, Ct);
        await other.ClaimJobAsync(_longRunningClaim, Ct);
        await other.ClaimJobAsync(new JobClaim(_otherNode, [_limited], ["PlainJob"], _lease), Ct);
        await RemoveAsync(other);
        await RemoveBatchesAsync(other);
        await other.PromoteDueJobsAsync(100, TimeSpan.FromSeconds(5), _otherNode, Ct);
        await MarkUnroutableAsync(other);
        await TriggerAsync(other, _other);
        await TriggerAsync(other, _skipper);

        var occurrenceClaim = new JobClaim(_stalledNode, [_limited], ["PlainJob"], _lease);
        var plainClaim = new JobClaim(_stalledNode, ["default"], ["PlainJob"], _lease);
        (await stalled.CreateOccurrenceAsync(Occurrence(_tick, OverlapPolicy.Skip, now.AddHours(-2)), "trigger", Ct)).Job.Should().NotBeNull();
        var earlier = (await stalled.ClaimJobAsync(occurrenceClaim, Ct))!;
        (await stalled.MarkJobSucceededAsync(earlier.Job.Id, earlier.LeaseToken, _stalledNode, parameters: null, null, Ct)).Should().NotBeNull();
        (await stalled.CreateOccurrenceAsync(Occurrence(_tick, OverlapPolicy.Skip, now.AddHours(-1)), "trigger", Ct)).Job.Should().NotBeNull();
        var running = (await stalled.ClaimJobAsync(occurrenceClaim, Ct))!;

        await stalled.CreateJobAsync(new NewJob("PlainJob", "{}", "default"), "client", Ct);
        var done = (await stalled.ClaimJobAsync(plainClaim, Ct))!;
        (await stalled.MarkJobSucceededAsync(done.Job.Id, done.LeaseToken, _stalledNode, parameters: null, null, Ct)).Should().NotBeNull();
        var batch = (await stalled.CreateBatchAsync(new NewBatch("nightly", [new NewJob("PlainJob", "{}", "batch")], []), "client", Ct)).BatchId!;
        var member = (await stalled.ClaimJobAsync(new JobClaim(_stalledNode, ["batch"], ["PlainJob"], _lease), Ct))!;
        (await stalled.MarkJobSucceededAsync(member.Job.Id, member.LeaseToken, _stalledNode, parameters: null, null, Ct)).Should().NotBeNull();
        var due = (await stalled.CreateJobAsync(new NewJob("PlainJob", "{}", "later", scheduledAt: now.AddHours(1)), "client", Ct)).JobId;
        await stalled.CreateJobAsync(new NewJob("PlainJob", "{}", "default"), "client", Ct);
        var expired = (await stalled.ClaimJobAsync(plainClaim, Ct))!;
        var waiting = (await stalled.CreateJobAsync(new NewJob("PlainJob", "{}", "default"), "client", Ct)).JobId;
        var waitingLimited = (await stalled.CreateJobAsync(new NewJob("PlainJob", "{}", _limited), "client", Ct)).JobId;

        // Both leases ended while the node was stalled, and the scheduled job came due.
        await db.ExecuteAsync(
            $"UPDATE bellhop.jobs SET lease_expires_at = DATEADD(SECOND, -30, SYSUTCDATETIME()) WHERE id IN ({running.Job.Id.Value}, {expired.Job.Id.Value});" +
            $"UPDATE bellhop.jobs SET scheduled_at = DATEADD(SECOND, -30, SYSUTCDATETIME()) WHERE id = {due.Value};");
        return new Scene(running, expired.Job.Id, waiting, waitingLimited, done.Job.Id, batch, due);
    }

    // The skipper's occurrences go to a queue no claim here reads, so its first job stays enqueued.
    private static NewOccurrence Occurrence(string name, OverlapPolicy overlap, DateTimeOffset scheduledFor) =>
        new(name, new NewJob("PlainJob", "{}", name == _tick ? _limited : "elsewhere"), overlap, 1, scheduledFor);

    // Each trigger moves the next run an hour on, so a job three hours overdue stays due for the setup's and the pass's.
    private static async Task<OccurrenceDecision> TriggerAsync(SqlServerJobStore store, string name)
    {
        var read = (await store.GetRecurringJobAsync(name, Ct))!;
        var write = RecurringJobWrite.Trigger(
            read, read.NextRunAt!.Value.AddHours(1), landsBefore: null, [Occurrence(name, read.OverlapPolicy, read.NextRunAt!.Value)], missed: null);
        return (await store.WriteRecurringJobAsync(write, _otherNode, Ct))!.Occurrences.Single();
    }

    private static Task<JobRemoval> RemoveAsync(SqlServerJobStore store) =>
        store.RemoveExpiredJobsAsync(TimeSpan.FromTicks(1), TimeSpan.FromTicks(1), TimeSpan.FromTicks(1), 100, _otherNode, Ct);

    private static Task<IReadOnlyList<BatchRemoval>> RemoveBatchesAsync(SqlServerJobStore store) =>
        store.RemoveExpiredBatchesAsync(TimeSpan.FromTicks(1), TimeSpan.FromTicks(1), TimeSpan.FromTicks(1), 100, _otherNode, Ct);

    // No node has sent a heartbeat, so every job that has waited at all is unroutable.
    private static Task<IReadOnlyList<JobInfo>> MarkUnroutableAsync(SqlServerJobStore store) =>
        store.MarkUnroutableJobsAsync(TimeSpan.FromTicks(1), TimeSpan.FromMinutes(1), 100, _otherNode, Ct);

    // The store's own success statement, run in a transaction the test keeps open: the node stalled after the statement
    // and before its commit, holding every lock the write took.
    private static async Task HoldSuccessAsync(SqlConnection session, SqlTransaction holding, ClaimedJob job)
    {
        await using var command = new SqlCommand(new StoreSql("bellhop").MarkJobSucceeded, session, holding);
        command.Parameters.Add(new SqlParameter("@namespace", SqlDbType.NVarChar, StoreNamespace.MaxLength) { Value = StoreNamespace.Default });
        command.Parameters.Add(new SqlParameter("@id", SqlDbType.BigInt) { Value = long.Parse(job.Job.Id.Value, CultureInfo.InvariantCulture) });
        command.Parameters.Add(new SqlParameter("@lease_token", SqlDbType.NVarChar, ClaimedJob.MaxLeaseTokenLength) { Value = job.LeaseToken });
        command.Parameters.Add(new SqlParameter("@node", SqlDbType.NVarChar, JobTransition.MaxNodeLength) { Value = _stalledNode });
        command.Parameters.Add(new SqlParameter("@parameters", SqlDbType.NVarChar, -1) { Value = DBNull.Value });
        await using var reader = await command.ExecuteReaderAsync(Ct);
        (await reader.ReadAsync(Ct)).Should().BeTrue("the stalled success marked its job");
        while (await reader.NextResultAsync(Ct))
        {
            while (await reader.ReadAsync(Ct))
            {
            }
        }
    }
}
