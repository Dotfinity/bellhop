using System.Net;
using System.Text.Json;
using Bellhop.Dashboard.Endpoints;
using Bellhop.Dashboard.Views;
using Bellhop.Jobs;
using Bellhop.Nodes;
using Bellhop.Storage;
using Bellhop.Tests.TestSupport;
using Microsoft.Extensions.Logging;

namespace Bellhop.Dashboard.Tests.Endpoints;

/// <summary>
/// <c>GET {path}/api/overview</c> over the in-memory store: job counts by state equal to the store's, the last minute's
/// throughput and failures, the worker nodes, one shared store read per PollInterval, and a store that cannot be read.
/// </summary>
public sealed class OverviewTests
{
    private const int _cases = 15;
    private const int _stepsPerCase = 25;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "REQ-307")]
    [Trait("Req", "NFR-41")]
    public async Task JobsInEveryState_AreShownWithTheStoresCountForEachState()
    {
        await using var app = await OverviewApp.StartAsync();
        var states = Enum.GetValues<JobState>();
        for (var i = 0; i < states.Length; i++)
        {
            for (var n = 0; n <= i; n++)
            {
                await app.InStateAsync(states[i]);
            }
        }

        var counts = OverviewApp.Counts(await app.FreshOverviewAsync());

        counts.Should().Equal(MemoryJobs.CountByState(app.Memory));
        counts.Values.Should().OnlyHaveUniqueItems("each state had its own number of jobs, so no count was read from another state");
    }

    [Fact]
    [Trait("Req", "REQ-307")]
    public async Task AnEmptyStore_ShowsEveryStateAsZero()
    {
        await using var app = await OverviewApp.StartAsync();

        var overview = await app.OverviewAsync();

        OverviewApp.Counts(overview).Values.Should().AllSatisfy(c => c.Should().Be(0));
        overview.GetProperty("recent").GetProperty("seconds").GetInt64().Should().Be(60);
        overview.GetProperty("nodes").GetArrayLength().Should().Be(0);
    }

    [Fact]
    [Trait("Req", "REQ-307")]
    public async Task OverGeneratedStateChanges_EveryCountShown_EqualsTheStoresCount()
    {
        await RandomCases.ForAllAsync(_cases, async random =>
        {
            await using var app = await OverviewApp.StartAsync();
            IJobStore store = app.Memory;
            var steps = new List<string>();
            for (var step = 0; step < _stepsPerCase; step++)
            {
                steps.Add(await ChangeAsync(app, store, random));

                OverviewApp.Counts(await app.FreshOverviewAsync()).Should().Equal(
                    MemoryJobs.CountByState(app.Memory), "after {0}", string.Join(", ", steps));
            }
        });
    }

    [Fact]
    [Trait("Req", "REQ-307")]
    public async Task ThroughputAndFailures_AreTheSuccessesAndFailedAttemptsOfTheLastMinute()
    {
        await using var app = await OverviewApp.StartAsync();
        await app.InStateAsync(JobState.Succeeded);
        app.Clock.Advance(TimeSpan.FromSeconds(30));
        await app.InStateAsync(JobState.Succeeded);
        await app.InStateAsync(JobState.Succeeded);
        await app.InStateAsync(JobState.Failed);
        await app.InStateAsync(JobState.DeadLettered);

        var recent = (await app.FreshOverviewAsync()).GetProperty("recent");
        (recent.GetProperty("seconds").GetInt64(), recent.GetProperty("succeeded").GetInt64(), recent.GetProperty("failedAttempts").GetInt64())
            .Should().Be((60L, 3L, 2L));

        // 31 s after the first success it is a minute old; the rest stay in the minute.
        app.Clock.Advance(TimeSpan.FromSeconds(30));
        recent = (await app.OverviewAsync()).GetProperty("recent");
        (recent.GetProperty("succeeded").GetInt64(), recent.GetProperty("failedAttempts").GetInt64()).Should().Be((2L, 2L));

        app.Clock.Advance(TimeSpan.FromSeconds(30));
        recent = (await app.OverviewAsync()).GetProperty("recent");
        (recent.GetProperty("succeeded").GetInt64(), recent.GetProperty("failedAttempts").GetInt64()).Should().Be((0L, 0L));
        OverviewApp.Counts(await app.OverviewAsync())[JobState.Succeeded].Should().Be(3, "the jobs are still stored");
    }

    [Fact]
    [Trait("Req", "REQ-307")]
    public async Task ARunningWorkerNode_IsListedUnderNodes_AsAlive()
    {
        await using var app = await OverviewApp.StartAsync(b => b.AddWorker());
        await Eventually.Async(() => app.Store.HeartbeatCalls >= 1, "the worker node has sent its heartbeat");
        var record = (await app.Memory.GetNodesAsync(Ct)).Single();

        var overview = await app.FreshOverviewAsync();

        var node = overview.GetProperty("nodes").EnumerateArray().Should().ContainSingle().Subject;
        node.GetProperty("node").GetString().Should().Be(record.Node);
        node.GetProperty("alive").GetBoolean().Should().BeTrue();
        node.GetProperty("lastHeartbeatAt").GetDateTimeOffset().Should().Be(record.LastHeartbeatAt);
        overview.GetProperty("worker").GetProperty("running").GetBoolean().Should().BeTrue();
    }

    [Fact]
    [Trait("Req", "REQ-307")]
    public async Task Nodes_AreOrderedById_AndALostOneIsListedAsNotAlive()
    {
        await using var app = await OverviewApp.StartAsync();
        await app.Memory.RecordHeartbeatAsync(new NodeHeartbeat("worker-b", []), Ct);
        app.Clock.Advance(TimeSpan.FromMinutes(5));
        await app.Memory.RecordHeartbeatAsync(new NodeHeartbeat("worker-a", []), Ct);

        var nodes = (await app.FreshOverviewAsync()).GetProperty("nodes").EnumerateArray()
            .Select(n => (n.GetProperty("node").GetString(), n.GetProperty("alive").GetBoolean())).ToList();

        nodes.Should().Equal(("worker-a", true), ("worker-b", false));
    }

    [Fact]
    [Trait("Req", "REQ-307")]
    [Trait("Req", "NFR-16")]
    public async Task MoreNodesThanAPage_ListsTheFirstPageById_SaysMoreFollow_AndStillSeesALiveWorkerPastIt_ButNoneSilentForADay()
    {
        await using var app = await OverviewApp.StartAsync();
        var ids = Enumerable.Range(0, DashboardOverview.MaxListedNodes + 1).Select(i => $"worker-{i:D3}").ToList();

        // A worker silent for longer than the nodes page's day sorts first, and is not listed.
        await app.Memory.RecordHeartbeatAsync(new NodeHeartbeat("worker-000-gone", []), Ct);
        app.Clock.Advance(NodesJson.History + TimeSpan.FromMinutes(1));
        foreach (var id in ids.SkipLast(1))
        {
            await app.Memory.RecordHeartbeatAsync(new NodeHeartbeat(id, []), Ct);
        }

        app.Clock.Advance(TimeSpan.FromMinutes(5));
        await app.Memory.RecordHeartbeatAsync(new NodeHeartbeat(ids[^1], []), Ct);

        var overview = await app.FreshOverviewAsync();

        overview.GetProperty("nodes").EnumerateArray().Select(n => n.GetProperty("node").GetString()).Should().Equal(ids.SkipLast(1));
        overview.GetProperty("moreNodes").GetBoolean().Should().BeTrue();
        overview.GetProperty("worker").GetProperty("running").GetBoolean().Should().BeTrue("the one live worker is past the listed page");
    }

    [Fact]
    [Trait("Req", "REQ-307")]
    [Trait("Req", "NFR-11")]
    public async Task ConcurrentRequestsWithinAPollInterval_ShareOneStoreRead_AndOnlyARequestReads()
    {
        const int requests = 20;
        await using var app = await OverviewApp.StartAsync();
        app.Clock.Advance(app.PollInterval * 10);
        app.Store.JobCountReads.Should().Be(0, "nothing asked for the overview yet");
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        app.Store.HoldJobCounts = release.Task;

        var responses = Enumerable.Range(0, requests).Select(_ => app.GetOverviewAsync()).ToList();
        await Eventually.Async(() => app.Store.JobCountReads >= 1, "the first request reads the store");
        release.SetResult();
        var bodies = new List<string>();
        foreach (var response in responses)
        {
            var answered = await response;
            answered.StatusCode.Should().Be(HttpStatusCode.OK);
            bodies.Add(await answered.Content.ReadAsStringAsync(Ct));
        }

        app.Store.JobCountReads.Should().Be(1, "{0} requests in one PollInterval share one read", requests);
        app.Store.NodeReads.Should().Be(2, "the shared read reads the latest heartbeat and a page of the nodes once each");
        bodies.Distinct().Should().ContainSingle();

        await app.InStateAsync(JobState.Enqueued);
        app.Clock.Advance(app.PollInterval - TimeSpan.FromTicks(1));
        OverviewApp.Counts(await app.OverviewAsync())[JobState.Enqueued].Should().Be(0, "within PollInterval the last read answers");
        app.Store.JobCountReads.Should().Be(1);

        app.Clock.Advance(TimeSpan.FromTicks(1));
        OverviewApp.Counts(await app.OverviewAsync())[JobState.Enqueued].Should().Be(1, "after PollInterval a new read answers");
        app.Store.JobCountReads.Should().Be(2);
    }

    [Fact]
    [Trait("Req", "REQ-307")]
    [Trait("Req", "NFR-41")]
    public async Task AStoreThatCannotBeRead_Answers503_LogsAWarningOnceThenDebug_AndRecoveryOnce()
    {
        await using var app = await OverviewApp.StartAsync();
        app.Store.JobCountsFailure = new InvalidOperationException("The store is down.");

        var failed = await app.GetOverviewAsync();

        failed.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        failed.Content.Headers.ContentType!.MediaType.Should().Be("application/problem+json");
        using (var problem = JsonDocument.Parse(await failed.Content.ReadAsStringAsync(Ct)))
        {
            problem.RootElement.GetProperty("status").GetInt32().Should().Be(503);
            problem.RootElement.GetProperty("detail").GetString().Should().Be("The store could not be read.");
        }

        app.Clock.Advance(app.PollInterval);
        (await app.GetOverviewAsync()).StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        app.Clock.Advance(app.PollInterval);
        (await app.GetOverviewAsync()).StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);

        var warning = app.App.Logged("DashboardOverviewReadFailed").Should().ContainSingle().Subject;
        (warning.EventId.Id, warning.Level).Should().Be((3005, LogLevel.Warning));
        warning.Exception.Should().BeOfType<InvalidOperationException>();
        var debug = app.App.Logged("DashboardOverviewReadStillFailing");
        debug.Should().HaveCount(2).And.AllSatisfy(e => (e.EventId.Id, e.Level).Should().Be((3006, LogLevel.Debug)));
        app.App.Logged("DashboardOverviewReadRecovered").Should().BeEmpty();

        app.Store.JobCountsFailure = null;
        app.Clock.Advance(app.PollInterval);
        (await app.GetOverviewAsync()).StatusCode.Should().Be(HttpStatusCode.OK);
        app.Clock.Advance(app.PollInterval);
        (await app.GetOverviewAsync()).StatusCode.Should().Be(HttpStatusCode.OK);

        var recovered = app.App.Logged("DashboardOverviewReadRecovered").Should().ContainSingle().Subject;
        (recovered.EventId.Id, recovered.Level).Should().Be((3007, LogLevel.Information));
        recovered.Message.Should().Contain("3 failed reads");
    }

    [Fact]
    [Trait("Req", "REQ-307")]
    public async Task AStoreThatStaysDown_IsWarnedAboutAgainOnceAMinute()
    {
        await using var app = await OverviewApp.StartAsync();
        app.Store.JobCountsFailure = new InvalidOperationException("The store is down.");

        for (var i = 0; i < 125; i++)
        {
            (await app.GetOverviewAsync()).StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
            app.Clock.Advance(TimeSpan.FromSeconds(1));
        }

        app.App.Logged("DashboardOverviewReadFailed").Should().HaveCount(3, "at 0 s, 60 s and 120 s");
        app.App.Logged("DashboardOverviewReadStillFailing").Should().HaveCount(122);
    }

    [Fact]
    [Trait("Req", "REQ-307")]
    [Trait("Req", "NFR-11")]
    public async Task WhileTheStoreCannotBeRead_RequestsWithinAPollInterval_StillShareOneRead()
    {
        await using var app = await OverviewApp.StartAsync();
        app.Store.JobCountsFailure = new InvalidOperationException("The store is down.");

        for (var i = 0; i < 5; i++)
        {
            (await app.GetOverviewAsync()).StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        }

        app.Store.JobCountReads.Should().Be(1, "the API documents at most one store read per PollInterval, however many requests ask");
    }

    /// <summary>One random change written to the store, through its own operations; what it did, for the failure message.</summary>
    private static async Task<string> ChangeAsync(OverviewApp app, IJobStore store, Random random)
    {
        var jobs = app.Memory.ListJobs();
        var job = jobs.Count > 0 && random.Next(4) > 0 ? random.Pick(jobs) : null;
        if (job is null)
        {
            var state = random.Pick(Enum.GetValues<JobState>());
            await app.InStateAsync(state);
            return $"new {state}";
        }

        switch (job.State)
        {
            case JobState.Enqueued when random.Chance():
                (await store.CancelJobAsync(job.Id, "operator", Ct))!.Changed.Should().BeTrue();
                return $"cancel {job.Id}";
            case JobState.Enqueued:
                var claimed = await store.ClaimJobAsync(new JobClaim("node-a", [job.Queue], [job.Name], MemoryJobs.Lease), Ct);
                return claimed is null ? "no claim" : $"claim {job.Id}";
            case JobState.Processing when job.LeaseOwner is not null:
                // The lease token is the store's own; the run's end is reached through recovery, as for a lost node.
                app.Clock.Advance(MemoryJobs.Lease + TimeSpan.FromSeconds(1));
                await store.RecoverExpiredLeasesAsync(100, "sweeper", Ct);
                return $"recover {job.Id}";
            case JobState.Scheduled or JobState.Failed:
                app.Clock.Advance(TimeSpan.FromDays(1));
                await store.PromoteDueJobsAsync(100, TimeSpan.FromSeconds(1), "promoter", Ct);
                return "promote";
            case JobState.Succeeded or JobState.DeadLettered or JobState.Cancelled when random.Chance():
                (await store.RequeueJobAsync(job.Id, "operator", null, Ct))!.Outcome.Should().Be(JobRequeueOutcome.Requeued);
                return $"requeue {job.Id}";
            default:
                (await store.DeleteJobAsync(job.Id, "operator", Ct)).Should().NotBeNull();
                return $"delete {job.Id}";
        }
    }
}
