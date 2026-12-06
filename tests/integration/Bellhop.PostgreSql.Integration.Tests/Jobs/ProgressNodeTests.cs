using Bellhop.Jobs;
using Bellhop.Storage;
using Microsoft.Extensions.Logging;

namespace Bellhop.PostgreSql.Tests.Jobs;

/// <summary>
/// Progress end to end on PostgreSQL: a worker node runs a handler that reports, and a store of the test's own reads
/// what was stored; a run that lost its lease to another node has its report refused by the store.
/// </summary>
public sealed class ProgressNodeTests(PostgresServer server)
{
    private static readonly EnqueueOptions _noTimeout = new() { Timeout = TimeSpan.FromDays(30) };

    // Only bounds a wait on an event that is due at once, so a broken build fails instead of hanging.
    private static readonly TimeSpan _within = TimeSpan.FromSeconds(30);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "REQ-166")]
    [Trait("Req", "TECH-16")]
    [Trait("Req", "TECH-31")]
    public async Task AWorkersHandler_StoresItsLatestProgress_WhileTheJobIsProcessing_AndItStaysOnceTheJobSucceeded()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        await using var reader = db.CreateStore();
        var (halfway, resume, mostly, finish) = (NewGate(), NewGate(), NewGate(), NewGate());
        var script = new FlowScript().On("work", async (ctx, _, ct) =>
        {
            await ctx.ReportProgressAsync(0.5, "copying files");
            halfway.TrySetResult();
            await resume.Task.WaitAsync(ct);
            await ctx.ReportProgressAsync(0.8);
            mostly.TrySetResult();
            await finish.Task.WaitAsync(ct);
        });
        var startedAt = await db.NowAsync();
        await using var node = await JobNode.StartAsync(store, worker: true, configure: b => b.AddFlowJobs(script), clock: startedAt);
        try
        {
            var id = (await node.Client.EnqueueAsync(new FlowJob("work"), _noTimeout, Ct)).JobId;
            await Polling.UntilAsync(
                () =>
                {
                    node.Clock.Advance(node.PollInterval);
                    return Task.FromResult(halfway.Task.IsCompleted);
                },
                "the handler reported half way");

            var reported = (await reader.GetJobAsync(id, Ct))!;
            reported.State.Should().Be(JobState.Processing);
            var half = reported.Progress!;
            (half.Fraction, half.Message, half.Attempt).Should().Be((0.5, "copying files", 1));
            half.ReportedAt.Should().BeOnOrAfter(startedAt, "the store's clock times the report");

            resume.SetResult();
            await mostly.Task.WaitAsync(_within, Ct);

            var replaced = (await reader.GetJobAsync(id, Ct))!;
            replaced.State.Should().Be(JobState.Processing);
            var most = replaced.Progress!;
            (most.Fraction, most.Message, most.Attempt).Should().Be((0.8, (string?)null, 1), "a report without a message leaves none");
            most.ReportedAt.Should().BeOnOrAfter(half.ReportedAt);

            finish.SetResult();
            await Polling.UntilAsync(
                async () =>
                {
                    node.Clock.Advance(node.PollInterval);
                    return (await reader.GetJobAsync(id, Ct))!.State == JobState.Succeeded;
                },
                "the job succeeded");

            (await reader.GetJobAsync(id, Ct))!.Progress.Should().BeEquivalentTo(most, "the job keeps its last progress once it has run");
        }
        finally
        {
            resume.TrySetResult();
            finish.TrySetResult();
        }
    }

    [Fact]
    [Trait("Req", "INV-128")]
    [Trait("Req", "REQ-166")]
    [Trait("Req", "TECH-31")]
    public async Task AReportOfARunWhoseLeaseWasLostToAnotherNode_IsRefusedByTheStore_LeavesTheJobUnchanged_AndIsWarnedAboutOnce()
    {
        await using var db = await server.CreateDatabaseAsync();
        await using var store = await db.CreateMigratedStoreAsync();
        await using var reader = db.CreateStore();
        var (started, release) = (NewGate(), NewGate());
        var script = new FlowScript().On("held", async (_, _, ct) =>
        {
            started.TrySetResult();
            await release.Task.WaitAsync(ct);
        });

        // One slot, held by the run, so the node cannot claim the job back once its lease is recovered.
        await using var node = await JobNode.StartAsync(
            store, worker: true, configure: b => b.AddFlowJobs(script).AddWorker(o => o.Concurrency = 1), clock: await db.NowAsync());
        try
        {
            var id = (await node.Client.EnqueueAsync(new FlowJob("held"), _noTimeout, Ct)).JobId;
            await Polling.UntilAsync(
                () =>
                {
                    node.Clock.Advance(node.PollInterval);
                    return Task.FromResult(started.Task.IsCompleted);
                },
                "the handler started");
            var context = script.Contexts["held"];
            await context.ReportProgressAsync(0.25, "while held");

            // The node's clock stands still from here, so the run never learns from a renewal that it lost the job.
            await db.MoveBackAsync(id, "lease_expires_at", (int)node.LeaseDuration.TotalSeconds + 60);
            await reader.RecoverExpiredLeasesAsync(10, "node-b", Ct);
            var name = (await reader.GetJobAsync(id, Ct))!.Name;
            var claimed = await reader.ClaimJobAsync(new JobClaim("node-b", ["default"], [name], TimeSpan.FromMinutes(5)), Ct);
            claimed!.Job.Id.Should().Be(id);
            (await reader.SetJobProgressAsync(id, claimed.LeaseToken, 0.1, "node b's run", Ct)).Should().BeTrue();
            var before = (await reader.GetJobAsync(id, Ct))!;
            var calls = node.Store.ProgressWrites.Count;

            await context.ReportProgressAsync(0.6, "stale").WaitAsync(_within, Ct);

            (await reader.GetJobAsync(id, Ct)).Should().BeEquivalentTo(before, "the store refused the stale run's report");
            node.Store.ProgressWrites.Should().HaveCount(calls + 1);
            var warning = node.Logged("StaleProgressRefused").Should().ContainSingle().Subject;
            (warning.EventId.Id, warning.Level, warning.Value("JobId")).Should().Be((2084, LogLevel.Warning, (object?)id));

            await context.ReportProgressAsync(0.9, "and again").WaitAsync(_within, Ct);

            node.Store.ProgressWrites.Should().HaveCount(calls + 1, "a refused run's later reports make no store call");
            node.Logged("StaleProgressRefused").Should().ContainSingle();
            var progress = (await reader.GetJobAsync(id, Ct))!.Progress!;
            (progress.Fraction, progress.Message, progress.Attempt).Should().Be((0.1, "node b's run", 2), "the new holder's progress stays");
        }
        finally
        {
            release.TrySetResult();
        }
    }

    private static TaskCompletionSource NewGate() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}
