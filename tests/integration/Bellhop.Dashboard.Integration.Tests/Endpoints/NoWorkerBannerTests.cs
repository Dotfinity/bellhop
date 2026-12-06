using System.Text.Json;
using Bellhop.Jobs;
using Bellhop.Nodes;
using Bellhop.Storage;
using Bellhop.Tests.TestSupport;
using Microsoft.Extensions.DependencyInjection;

namespace Bellhop.Dashboard.Tests.Endpoints;

/// <summary>
/// The no-worker condition as the JSON API reports it (<c>worker</c> in the overview), which every page's banner shows:
/// no node with the worker registered has sent a heartbeat within NodeLostAfter, judged at the store's time.
/// </summary>
public sealed class NoWorkerBannerTests
{
    private const int _cases = 40;
    private const int _stepsPerCase = 30;

    private static readonly TimeSpan _tick = TimeSpan.FromTicks(1);
    private static readonly TimeSpan _nodeLostAfter = TimeSpan.FromMinutes(5);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "REQ-341")]
    public async Task TheOnlyWorkersLastHeartbeat_MoreThanNodeLostAfterAgo_IsNotRunning_LastSeenThen()
    {
        await using var app = await OverviewApp.StartAsync();
        await app.Memory.RecordHeartbeatAsync(new NodeHeartbeat("worker-1", []), Ct);
        var seen = app.Clock.GetUtcNow();
        app.Clock.Advance(_nodeLostAfter + TimeSpan.FromSeconds(1));

        var worker = Worker(await app.OverviewAsync());

        worker.Should().Be(new WorkerStatus(false, seen));
    }

    [Fact]
    [Trait("Req", "REQ-341")]
    public async Task NoWorkerEverConnected_IsNotRunning_WithNoTime()
    {
        await using var app = await OverviewApp.StartAsync(b => b.AddClient());
        app.Clock.Advance(TimeSpan.FromHours(1));

        var overview = await app.OverviewAsync();

        overview.GetProperty("worker").GetProperty("lastSeenAt").ValueKind.Should().Be(JsonValueKind.Null);
        Worker(overview).Should().Be(new WorkerStatus(false, null));
    }

    [Fact]
    [Trait("Req", "REQ-341")]
    public async Task AWorkerHeartbeatWithinNodeLostAfter_IsRunning()
    {
        await using var app = await OverviewApp.StartAsync();
        await app.Memory.RecordHeartbeatAsync(new NodeHeartbeat("worker-1", []), Ct);
        var seen = app.Clock.GetUtcNow();
        app.Clock.Advance(_nodeLostAfter - _tick);

        Worker(await app.OverviewAsync()).Should().Be(new WorkerStatus(true, seen));
    }

    [Fact]
    [Trait("Req", "REQ-341")]
    [Trait("Req", "REQ-60")]
    public async Task WithTheDefaults_AWorkerThatStoppedFourMinutesAgo_IsStillRunning_AndIsLostAtFive()
    {
        await using var worker = await OverviewApp.StartAsync(b => b.AddWorker(), mapped: false);
        await using var web = await OverviewApp.StartAsync(b => b.AddClient(), shared: worker);
        await Eventually.Async(() => worker.Store.HeartbeatCalls >= 1, "the worker has sent its heartbeat");
        await worker.App.App.StopAsync(Ct);
        var last = (await web.Memory.GetNodesAsync(Ct)).Should().ContainSingle().Subject.LastHeartbeatAt;
        web.Options.NodeLostAfter.Should().Be(_nodeLostAfter, "the default");

        web.Clock.Advance(last + TimeSpan.FromMinutes(4) - web.Clock.GetUtcNow());
        Worker(await web.OverviewAsync()).Should().Be(new WorkerStatus(true, last), "a rolling deploy does not bring the banner up");

        web.Clock.Advance(TimeSpan.FromMinutes(1));
        Worker(await web.OverviewAsync()).Should().Be(new WorkerStatus(false, last));
    }

    [Fact]
    [Trait("Req", "REQ-341")]
    public async Task OnlyNodesWithoutTheWorker_SendNoHeartbeat_SoNoWorkerIsRunning()
    {
        await using var web = await OverviewApp.StartAsync(b => b.AddClient());
        await using var dashboardOnly = await OverviewApp.StartAsync(shared: web);

        for (var i = 0; i < 20; i++)
        {
            web.Clock.Advance(TimeSpan.FromSeconds(30));
            await Task.Yield();
        }

        web.Store.HeartbeatCalls.Should().Be(0, "client and dashboard nodes send no heartbeat");
        foreach (var app in new[] { web, dashboardOnly })
        {
            var overview = await app.OverviewAsync();
            overview.GetProperty("nodes").GetArrayLength().Should().Be(0);
            Worker(overview).Should().Be(new WorkerStatus(false, null));
        }
    }

    [Fact]
    [Trait("Req", "REQ-341")]
    [Trait("Req", "REQ-60")]
    public async Task ANodeLostAfterShorterThanTheDefault_IsWhatTheConditionWaitsFor()
    {
        var shorter = TimeSpan.FromMinutes(1);
        await using var app = await OverviewApp.StartAsync(options: o => o.NodeLostAfter = shorter);
        await app.Memory.RecordHeartbeatAsync(new NodeHeartbeat("worker-1", []), Ct);
        var seen = app.Clock.GetUtcNow();

        app.Clock.Advance(shorter - app.PollInterval);
        Worker(await app.OverviewAsync()).Should().Be(new WorkerStatus(true, seen));

        // One PollInterval on, so the read is a new one.
        app.Clock.Advance(app.PollInterval);
        Worker(await app.OverviewAsync()).Should().Be(new WorkerStatus(false, seen), "exactly the shorter NodeLostAfter has passed");
    }

    [Fact]
    [Trait("Req", "REQ-341")]
    [Trait("Req", "TECH-12")]
    public async Task OverGeneratedHeartbeatsStopsAndClockMoves_RunningIsExactlyWhetherAHeartbeatIsWithinNodeLostAfter()
    {
        string[] workers = ["worker-a", "worker-b", "worker-c"];
        var exactlyAtTheEdge = 0;

        await RandomCases.ForAllAsync(_cases, async random =>
        {
            await using var app = await OverviewApp.StartAsync();

            // Every step is at least PollInterval, so no read is answered from the cache; some land exactly on the edge.
            var poll = app.PollInterval;
            TimeSpan[] advances =
            [
                poll, poll * 30, poll * 60, poll * 120, _nodeLostAfter - poll, _nodeLostAfter, _nodeLostAfter + poll,
            ];
            advances.Should().OnlyContain(a => a >= poll);
            var sending = workers.ToHashSet(StringComparer.Ordinal);
            var heartbeats = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
            var steps = new List<string>();
            for (var step = 0; step < _stepsPerCase; step++)
            {
                switch (random.Next(4))
                {
                    case 0 when sending.Count > 0:
                        var stopped = random.Pick(sending.Order(StringComparer.Ordinal).ToList());
                        sending.Remove(stopped);
                        steps.Add($"stop {stopped}");
                        break;
                    case 1 or 2 when sending.Count > 0:
                        var node = random.Pick(sending.Order(StringComparer.Ordinal).ToList());
                        await app.Memory.RecordHeartbeatAsync(new NodeHeartbeat(node, []), Ct);
                        heartbeats[node] = app.Clock.GetUtcNow();
                        steps.Add($"heartbeat {node}");
                        break;
                    default:
                        if (random.Next(8) == 0)
                        {
                            sending.UnionWith(workers);
                            steps.Add("restart all");
                        }

                        break;
                }

                // Every read is at least PollInterval after the last, so none is answered from the cache.
                var advance = random.Pick(advances);
                app.Clock.Advance(advance);
                steps.Add($"+{advance}");
                var now = app.Clock.GetUtcNow();
                if (heartbeats.Values.Any(at => now - at == _nodeLostAfter))
                {
                    exactlyAtTheEdge++;
                }

                var expected = new WorkerStatus(
                    heartbeats.Values.Any(at => now - at < _nodeLostAfter),
                    heartbeats.Count == 0 ? null : heartbeats.Values.Max());
                var overview = await app.OverviewAsync();
                var because = string.Join(", ", steps);

                Worker(overview).Should().Be(expected, because);
                overview.GetProperty("nodes").EnumerateArray()
                    .Select(n => (n.GetProperty("node").GetString()!, n.GetProperty("alive").GetBoolean()))
                    .Should().Equal(heartbeats.OrderBy(h => h.Key, StringComparer.Ordinal).Select(h => (h.Key, now - h.Value < _nodeLostAfter)), because);
            }
        });

        exactlyAtTheEdge.Should().BeGreaterThan(0, "the run must reach an instant exactly NodeLostAfter after a heartbeat");
    }

    [Fact]
    [Trait("Req", "SCN-308")]
    [Trait("Req", "REQ-341")]
    [Trait("Req", "REQ-307")]
    public async Task WebApiWithTheClientAndTheDashboard_TheOnlyWorkerStoppedTenMinutesAgo_ThreeJobsEnqueued()
    {
        await using var worker = await OverviewApp.StartAsync(b => b.AddWorker().AddJob<BannerJob, BannerJobHandler>(), mapped: false);
        await using var web = await OverviewApp.StartAsync(b => b.AddClient().AddJob<BannerJob, BannerJobHandler>(), shared: worker);
        await Eventually.Async(() => worker.Store.HeartbeatCalls >= 1, "the worker service has sent its heartbeat");
        await worker.App.App.StopAsync(Ct);
        var last = (await web.Memory.GetNodesAsync(Ct)).Should().ContainSingle().Subject.LastHeartbeatAt;
        web.Clock.Advance(last + TimeSpan.FromMinutes(10) - web.Clock.GetUtcNow());

        var client = web.App.App.Services.GetRequiredService<IJobClient>();
        var jobs = new List<JobId>();
        for (var i = 0; i < 3; i++)
        {
            jobs.Add((await client.EnqueueAsync(new BannerJob(), ct: Ct)).JobId);
        }

        var overview = await web.FreshOverviewAsync();

        Worker(overview).Should().Be(new WorkerStatus(false, last), "the banner shows the time the worker was last seen");
        OverviewApp.Counts(overview)[JobState.Enqueued].Should().Be(3);
        overview.GetProperty("nodes").EnumerateArray().Should().ContainSingle().Which.GetProperty("alive").GetBoolean().Should().BeFalse();
        foreach (var id in jobs)
        {
            (await web.Memory.GetJobAsync(id, Ct))!.State.Should().Be(JobState.Enqueued);
        }
    }

    [Fact]
    [Trait("Req", "REQ-341")]
    [Trait("Req", "REQ-315")]
    [Trait("Req", "NFR-41")]
    public async Task OnAnOpenStream_TheConditionComesUpWhenTheHeartbeatAgesPastNodeLostAfter_AndGoesWhenAWorkerReturns()
    {
        // Shorter than a stream's lifetime, so the whole change is seen on one open response.
        var nodeLostAfter = TimeSpan.FromMinutes(1);
        await using var app = await OverviewApp.StartAsync(options: o => o.NodeLostAfter = nodeLostAfter);
        await app.Memory.RecordHeartbeatAsync(new NodeHeartbeat("worker-1", []), Ct);
        var seen = app.Clock.GetUtcNow();
        await using var stream = await app.OpenStreamAsync();
        Worker(await stream.NextOverviewAsync()).Should().Be(new WorkerStatus(true, seen));

        var lost = await app.RunUntilNextOverviewAsync(stream, TimeSpan.FromSeconds(1));

        Worker(lost).Should().Be(new WorkerStatus(false, seen));
        (app.Clock.GetUtcNow() - seen).Should().BeGreaterThanOrEqualTo(nodeLostAfter);

        await app.Memory.RecordHeartbeatAsync(new NodeHeartbeat("worker-1", []), Ct);
        var back = app.Clock.GetUtcNow();
        var returned = await app.RunUntilNextOverviewAsync(stream, TimeSpan.FromSeconds(1));

        Worker(returned).Should().Be(new WorkerStatus(true, back));
    }

    private static WorkerStatus Worker(JsonElement overview)
    {
        var worker = overview.GetProperty("worker");
        worker.EnumerateObject().Select(p => p.Name).Should().BeEquivalentTo(["running", "lastSeenAt"]);
        var lastSeen = worker.GetProperty("lastSeenAt");
        return new WorkerStatus(worker.GetProperty("running").GetBoolean(), lastSeen.ValueKind == JsonValueKind.Null ? null : lastSeen.GetDateTimeOffset());
    }

    private sealed record WorkerStatus(bool Running, DateTimeOffset? LastSeen);

    public sealed record BannerJob : IJob;

    public sealed class BannerJobHandler : IJobHandler<BannerJob>
    {
        public Task HandleAsync(BannerJob job, JobContext ctx, CancellationToken ct) => Task.CompletedTask;
    }
}
