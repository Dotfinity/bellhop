using System.Net;
using System.Text.Json;
using Bellhop.Dashboard.Endpoints;
using Bellhop.Dashboard.Streaming;
using Bellhop.Dashboard.Views;
using Bellhop.Nodes;
using Bellhop.Storage.Conformance.Checks;
using Bellhop.Storage;
using Bellhop.Tests.TestSupport;
using Microsoft.Extensions.DependencyInjection;

namespace Bellhop.Dashboard.Tests.Endpoints;

/// <summary>
/// The nodes page's data over HTTP: each node's heartbeat and latest sample, its last 24 hours in five-minute means, and
/// the stream that sends them again each NodeSampleInterval, with the heartbeats and samples written straight into the
/// store on the app's fake clock.
/// </summary>
public sealed class DashboardNodesTests
{
    private const string _nodesPath = TestApp.Path + "/api/nodes";
    private const string _streamPath = _nodesPath + "/events";

    private static readonly DateTimeOffset _now = OverviewApp.Start;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "REQ-313")]
    public async Task TwoWorkerNodes_AreEachShownWithTheirHeartbeat_Concurrency_InFlightJobs_AndLatestFigures()
    {
        await using var app = await OverviewApp.StartAsync(b => b.AddClient());
        await app.Memory.RecordHeartbeatAsync(new NodeHeartbeat("worker-a", []), Ct);
        await app.Memory.RecordHeartbeatAsync(new NodeHeartbeat("worker-b", []), Ct);
        var latestA = Sample("worker-a", _now.AddSeconds(-15), cpu: 0.25, workingSet: 100_000_000, gcHeap: 40_000_000, queue: 7, inFlight: 3, concurrency: 4, utilisation: 0.75);
        var latestB = Sample("worker-b", _now.AddSeconds(-5), cpu: 0.5, workingSet: 300_000_000, gcHeap: 90_000_000, queue: 0, inFlight: 1, concurrency: 16, utilisation: 0.0625);
        await WriteAsync(
            app,
            Sample("worker-a", _now.AddSeconds(-30), cpu: 0.9, workingSet: 1, gcHeap: 1, queue: 99, inFlight: 4, concurrency: 4, utilisation: 1),
            latestA,
            Sample("worker-b", _now.AddMinutes(-1), cpu: 0.1, workingSet: 2, gcHeap: 2, queue: 50, inFlight: 16, concurrency: 16, utilisation: 1),
            latestB);

        var list = await GetAsync(app);

        list.GetProperty("nodes").EnumerateArray().Select(n => n.GetProperty("node").GetString()).Should().Equal("worker-a", "worker-b");
        foreach (var (id, latest) in new[] { ("worker-a", latestA), ("worker-b", latestB) })
        {
            var node = Node(list, id);
            node.GetProperty("worker").GetBoolean().Should().BeTrue();
            var heartbeat = node.GetProperty("heartbeat");
            (heartbeat.GetProperty("lastAt").GetDateTimeOffset(), heartbeat.GetProperty("state").GetString()).Should().Be((_now, "alive"));
            ShouldShow(node.GetProperty("latest"), latest);
        }
    }

    [Fact]
    [Trait("Req", "REQ-313")]
    public async Task SamplesSpanningThirtyHours_AreChartedOverTheLast24Hours_InFiveMinuteMeans_AndNoneOlder()
    {
        await using var app = await OverviewApp.StartAsync(b => b.AddClient());
        await app.Memory.RecordHeartbeatAsync(new NodeHeartbeat("worker-a", []), Ct);

        // A sample a minute, from 30 hours ago to now; in each five-minute step the figures are 0 to 4, a mean of 2.
        var samples = Enumerable.Range(0, (30 * 60) + 1)
            .Select(minute => _now.AddMinutes(minute - (30 * 60)))
            .Select(at => Sample("worker-a", at, cpu: at.Minute % 5 / 10.0, workingSet: 1000 * (at.Minute % 5), gcHeap: 100 * (at.Minute % 5), queue: at.Minute % 5, inFlight: at.Minute % 5, concurrency: 4, utilisation: at.Minute % 5 / 4.0))
            .ToArray();
        await WriteAsync(app, samples);

        var node = Node(await GetAsync(app), "worker-a");

        var history = node.GetProperty("history").EnumerateArray().ToList();
        var times = history.Select(p => p.GetProperty("at").GetDateTimeOffset()).ToList();
        times.Should().BeInAscendingOrder().And.OnlyContain(at => at >= _now.AddHours(-24) && at <= _now, "the chart covers the 24 hours before now and nothing older");
        times.Should().HaveCount((24 * 12) + 1, "a point per five-minute step, and the step that began now");
        (times[0], times[^1]).Should().Be((_now.AddHours(-24).AddMinutes(4), _now), "each point is placed at its step's last sample");
        foreach (var point in history.SkipLast(1))
        {
            point.GetProperty("cpu").GetDouble().Should().BeApproximately(0.2, 1e-9);
            point.GetProperty("workingSet").GetDouble().Should().Be(2000);
            point.GetProperty("gcHeap").GetDouble().Should().Be(200);
            point.GetProperty("threadPoolQueue").GetDouble().Should().Be(2);
            point.GetProperty("inFlight").GetDouble().Should().Be(2);
            point.GetProperty("workerUtilisation").GetDouble().Should().Be(0.5);
        }

        history[^1].GetProperty("inFlight").GetDouble().Should().Be(0, "the step that began now holds only the sample taken now");
        ShouldShow(node.GetProperty("latest"), samples[^1]);
    }

    [Fact]
    [Trait("Req", "REQ-313")]
    public async Task ANodeWithoutTheWorker_IsListedFromItsSamples_WithNoHeartbeat_ConcurrencyOrUtilisation()
    {
        await using var app = await OverviewApp.StartAsync(b => b.AddClient());
        var latest = Sample("client-1", _now.AddSeconds(-15), cpu: 0.125, workingSet: 50_000_000, gcHeap: 10_000_000, queue: 2, inFlight: 0, concurrency: null, utilisation: null);
        await WriteAsync(app, latest);

        var node = Node(await GetAsync(app), "client-1");

        node.GetProperty("worker").GetBoolean().Should().BeFalse();
        node.GetProperty("heartbeat").ValueKind.Should().Be(JsonValueKind.Null);
        ShouldShow(node.GetProperty("latest"), latest);
        var point = node.GetProperty("history").EnumerateArray().Should().ContainSingle().Subject;
        point.GetProperty("workerUtilisation").ValueKind.Should().Be(JsonValueKind.Null);
    }

    [Fact]
    [Trait("Req", "REQ-313")]
    public async Task ANodePastNodeLostAfter_ShowsLost_AndAStoppedNode_ShowsStopped_KeepingTheirLastHeartbeat()
    {
        await using var app = await OverviewApp.StartAsync(b => b.AddClient());
        await app.Memory.RecordHeartbeatAsync(new NodeHeartbeat("lost-node", []), Ct);
        await app.Memory.RecordHeartbeatAsync(new NodeHeartbeat("stopped-node", []), Ct);
        await app.Memory.RecordNodeStoppedAsync("stopped-node", Ct);
        var lostAfter = app.Options.NodeLostAfter;

        app.Clock.Advance(lostAfter - TimeSpan.FromTicks(1));
        await app.Memory.RecordHeartbeatAsync(new NodeHeartbeat("alive-node", []), Ct);
        var before = await GetAsync(app);
        app.Clock.Advance(TimeSpan.FromTicks(1));
        var after = await GetAsync(app);

        States(before).Should().Equal(("alive-node", "alive"), ("lost-node", "alive"), ("stopped-node", "stopped"));
        States(after).Should().Equal(("alive-node", "alive"), ("lost-node", "lost"), ("stopped-node", "stopped"));
        Node(after, "lost-node").GetProperty("heartbeat").GetProperty("lastAt").GetDateTimeOffset().Should().Be(_now);
        Node(after, "stopped-node").GetProperty("heartbeat").GetProperty("lastAt").GetDateTimeOffset().Should().Be(_now);
    }

    [Fact]
    [Trait("Req", "REQ-313")]
    public async Task ANodeThatNeitherSentAHeartbeatNorTookASampleInTheLast24Hours_IsNoLongerListed()
    {
        await using var app = await OverviewApp.StartAsync(b => b.AddClient());
        await app.Memory.RecordHeartbeatAsync(new NodeHeartbeat("stopped-node", []), Ct);
        await app.Memory.RecordNodeStoppedAsync("stopped-node", Ct);
        await app.Memory.RecordHeartbeatAsync(new NodeHeartbeat("sampling-worker", []), Ct);
        await WriteAsync(app, Sample("client-node", _now, cpu: 0.1, workingSet: 1, gcHeap: 1, queue: 0, inFlight: 0, concurrency: null, utilisation: null));

        // A day on, the worker still samples itself but sends no heartbeat in the window; the others are silent.
        app.Clock.Advance(NodesJson.History);
        var atTheEdge = await GetAsync(app);
        app.Clock.Advance(TimeSpan.FromTicks(1));
        await WriteAsync(app, Sample("sampling-worker", app.Clock.GetUtcNow(), cpu: 0.1, workingSet: 1, gcHeap: 1, queue: 0, inFlight: 0, concurrency: 2, utilisation: 0));
        var after = await GetAsync(app);

        // The dashboard's own node samples itself meanwhile, and is listed for that; it is left out here.
        var own = app.App.App.Services.GetRequiredService<NodeIdentity>().Id;
        Ids(atTheEdge).Where(id => id != own).Should().Equal(
            ["client-node", "sampling-worker", "stopped-node"], "a heartbeat or a sample exactly 24 hours old is still in the window");
        Ids(after).Where(id => id != own).Should().Equal(
            ["sampling-worker"], "a node id is new at each start, so a node silent for longer is gone for good");
        var worker = Node(after, "sampling-worker");
        worker.GetProperty("heartbeat").ValueKind.Should().Be(JsonValueKind.Null);
        worker.GetProperty("worker").GetBoolean().Should().BeTrue("its samples give the worker's concurrency");
    }

    [Fact]
    [Trait("Req", "REQ-313")]
    [Trait("Req", "REQ-314")]
    public async Task ADashboardOnlyNode_WritesItsOwnSamples_AndListsItselfAsANodeWithoutTheWorker()
    {
        await using var app = await OverviewApp.StartAsync();
        var id = app.App.App.Services.GetRequiredService<NodeIdentity>().Id;

        await Eventually.Async(() => app.Store.SampleWrites >= 2, "the node wrote two samples", meanwhile: () => app.Clock.Advance(TimeSpan.FromSeconds(1)));

        var stored = await app.Memory.AllNodeSamplesAsync(DateTimeOffset.MinValue, Ct);
        stored.Should().HaveCountGreaterThanOrEqualTo(2).And.OnlyContain(s => s.Node == id && s.Concurrency == null && s.WorkerUtilisation == null && s.InFlight == 0);
        var node = Node(await GetAsync(app), id);
        node.GetProperty("worker").GetBoolean().Should().BeFalse();
        node.GetProperty("heartbeat").ValueKind.Should().Be(JsonValueKind.Null);
    }

    [Fact]
    [Trait("Req", "REQ-313")]
    [Trait("Req", "NFR-16")]
    public async Task TheNodesList_IsPaged_AndWalkingNext_ListsEveryNodeOfTheLast24HoursOnce_WithoutTheWorkerOrWith_AndItsSamples()
    {
        await using var app = await OverviewApp.StartAsync(b => b.AddClient());
        var ids = Enumerable.Range(0, DashboardNodes.PageSize + 1).Select(i => $"worker-{i:D3}").ToList();
        foreach (var id in ids)
        {
            await app.Memory.RecordHeartbeatAsync(new NodeHeartbeat(id, []), Ct);
            await WriteAsync(app, Sample(id, _now, cpu: 0.5, workingSet: 1, gcHeap: 1, queue: 0, inFlight: 1, concurrency: 2, utilisation: 0.5));
        }

        // A node without the worker, seen by its samples alone, among them; and a worker silent for longer than a day.
        ids.Insert(1, "worker-000-client");
        await WriteAsync(app, Sample(ids[1], _now, cpu: 0.5, workingSet: 1, gcHeap: 1, queue: 0, inFlight: 0, concurrency: null, utilisation: null));
        app.Clock.Advance(TimeSpan.FromHours(1));
        await app.Memory.RecordHeartbeatAsync(new NodeHeartbeat("worker-000-gone", []), Ct);
        app.Clock.Advance(NodesJson.History + TimeSpan.FromMinutes(1));
        foreach (var id in ids)
        {
            if (id.EndsWith("-client", StringComparison.Ordinal))
            {
                await WriteAsync(app, Sample(id, app.Clock.GetUtcNow(), cpu: 0.5, workingSet: 1, gcHeap: 1, queue: 0, inFlight: 0, concurrency: null, utilisation: null));
            }
            else
            {
                await app.Memory.RecordHeartbeatAsync(new NodeHeartbeat(id, []), Ct);
                await WriteAsync(app, Sample(id, app.Clock.GetUtcNow(), cpu: 0.5, workingSet: 1, gcHeap: 1, queue: 0, inFlight: 1, concurrency: 2, utilisation: 0.5));
            }
        }

        // The dashboard's own node samples itself meanwhile, and is listed for that; it is left out here.
        var own = app.App.App.Services.GetRequiredService<NodeIdentity>().Id;

        var pages = new List<List<string?>>();
        string? after = null;
        do
        {
            var list = await Json.ReadAsync(await app.App.GetAsync(after is null ? _nodesPath : $"{_nodesPath}?after={Uri.EscapeDataString(after)}"));
            var page = Ids(list);
            pages.Add([.. page.Where(id => id != own)]);
            page.Should().OnlyContain(id => Node(list, id!).GetProperty("latest").ValueKind == JsonValueKind.Object, "each listed node's samples are read");
            after = list.GetProperty("next").GetString();
            if (after is not null)
            {
                after.Should().Be(page[^1], "the next page starts after the last record read");
            }

            pages.Count.Should().BeLessThan(5, "the walk ends");
        }
        while (after is not null);

        pages.Should().HaveCount(2, "a page holds {0} nodes and the last the rest", DashboardNodes.PageSize);
        pages.SelectMany(p => p).Should().Equal(ids, "no page holds a node silent for longer than a day, and none is short of one");
        var (status, _) = await StatusAsync(app, _nodesPath + "?after=%20lead");
        status.Should().Be(HttpStatusCode.BadRequest);
        (status, _) = await StatusAsync(app, _streamPath + "?after=a&after=b");
        status.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    [Trait("Req", "REQ-313")]
    [Trait("Req", "REQ-315")]
    [Trait("Req", "NFR-16")]
    public async Task TheStream_FollowsThePageItWasOpenedWith()
    {
        await using var app = await OverviewApp.StartAsync(b => b.AddClient());
        foreach (var id in new[] { "worker-a", "worker-b" })
        {
            await app.Memory.RecordHeartbeatAsync(new NodeHeartbeat(id, []), Ct);
        }

        var own = app.App.App.Services.GetRequiredService<NodeIdentity>().Id;
        await using var stream = await app.App.OpenStreamAsync(_streamPath + "?after=worker-a");
        var first = await stream.NextEventAsync("nodes");

        Ids(first).Where(id => id != own).Should().Equal("worker-b");
        first.GetProperty("next").ValueKind.Should().Be(JsonValueKind.Null);
    }

    [Fact]
    [Trait("Req", "REQ-313")]
    [Trait("Req", "REQ-315")]
    public async Task AChangeOfInFlightJobs_IsSentOnTheStream_OneNodeSampleIntervalAfterTheLastEvent()
    {
        var clock = new WaitRecordingClock(_now);
        await using var app = await OverviewApp.StartAsync(b => b.AddClient(), clock: clock);
        await app.Memory.RecordHeartbeatAsync(new NodeHeartbeat("worker-a", []), Ct);
        await WriteAsync(app, Sample("worker-a", _now, cpu: 0.25, workingSet: 1000, gcHeap: 100, queue: 0, inFlight: 1, concurrency: 4, utilisation: 0.25));
        var interval = app.Options.NodeSampleInterval;

        // A second on, so the stream's waits start at a time none of the node's own waits did.
        clock.Advance(TimeSpan.FromSeconds(1));
        var opened = clock.GetUtcNow();
        await using var stream = await app.App.OpenStreamAsync(_streamPath);
        var first = await stream.NextEventAsync("nodes");
        Node(first, "worker-a").GetProperty("latest").GetProperty("inFlight").GetInt32().Should().Be(1);

        // The tick's deadline and the wait for the next tick, both of one interval: the stream is parked.
        await Eventually.Async(() => clock.Started.Count(w => w.StartedAt == opened && w.DueTime == interval) >= 2, "the stream waits for its next tick");
        await WriteAsync(app, Sample("worker-a", opened, cpu: 0.25, workingSet: 1000, gcHeap: 100, queue: 0, inFlight: 3, concurrency: 4, utilisation: 0.5));
        var reads = app.Store.SampleReads;
        var next = stream.NextEventAsync("nodes");
        clock.Advance(interval - TimeSpan.FromTicks(1));
        await Task.Delay(50, Ct);
        next.IsCompleted.Should().BeFalse("the stream sends the nodes once per NodeSampleInterval");
        app.Store.SampleReads.Should().Be(reads);
        clock.Advance(TimeSpan.FromTicks(1));
        var changed = await next.WaitAsync(TimeSpan.FromSeconds(10), Ct);

        changed.GetProperty("at").GetDateTimeOffset().Should().Be(opened + interval);
        Node(changed, "worker-a").GetProperty("latest").GetProperty("inFlight").GetInt32().Should().Be(3, "the page shows the change without a reload");
        app.Store.SampleReads.Should().Be(reads + 1, "one read per tick");
    }

    [Fact]
    [Trait("Req", "REQ-313")]
    [Trait("Req", "REQ-315")]
    [Trait("Req", "NFR-11")]
    public async Task WithANodeSampleIntervalLongerThanTheKeepAlive_TheStream_ReadsTheStoreOncePerInterval()
    {
        var interval = TimeSpan.FromMinutes(1);
        var clock = new WaitRecordingClock(_now);
        await using var app = await OverviewApp.StartAsync(b => b.AddClient(), o => o.NodeSampleInterval = interval, clock: clock);
        await app.Memory.RecordHeartbeatAsync(new NodeHeartbeat("worker-a", []), Ct);

        // A second on, so the stream's waits start at a time none of the node's own waits did.
        clock.Advance(TimeSpan.FromSeconds(1));
        var opened = clock.GetUtcNow();
        await using var stream = await app.App.OpenStreamAsync(_streamPath);
        await stream.NextEventAsync("nodes");
        var reads = app.Store.SampleReads;
        var next = stream.NextEventAsync("nodes");

        // Each keep-alive tick before the interval is up reads nothing and sends no event.
        for (var keepAlive = 1; keepAlive <= 3; keepAlive++)
        {
            var at = opened + (DashboardEventStream.KeepAliveInterval * keepAlive);
            // The tick's deadline and the wait for the next tick both end there: the stream is parked.
            await Eventually.Async(() => clock.Started.Count(w => w.StartedAt + w.DueTime == at) >= 2, "the stream waits for its keep-alive tick");
            clock.Advance(at - clock.GetUtcNow());
            await Task.Delay(50, Ct);
            next.IsCompleted.Should().BeFalse("no read is due {0} into a one-minute interval", at - opened);
            app.Store.SampleReads.Should().Be(reads);
        }

        var due = opened + interval;
        await Eventually.Async(() => clock.Started.Count(w => w.StartedAt + w.DueTime == due) >= 2, "the stream waits for its next tick");
        clock.Advance(due - clock.GetUtcNow());
        var changed = await next.WaitAsync(TimeSpan.FromSeconds(10), Ct);

        changed.GetProperty("at").GetDateTimeOffset().Should().Be(due);
        app.Store.SampleReads.Should().Be(reads + 1, "one read per NodeSampleInterval");
    }

    [Fact]
    [Trait("Req", "REQ-313")]
    [Trait("Req", "INV-301")]
    public async Task TheNodesListAndStream_NeedViewPermissionOnly()
    {
        await using var app = await OverviewApp.StartAsync(
            b => b.AddClient(),
            protect: d => d.RequirePermissionPolicies(TestAuth.ViewPolicy, TestAuth.OperatePolicy),
            environment: "Production");
        var viewer = new Principal("vic", "view");

        (await app.App.GetAsync(_nodesPath, viewer)).StatusCode.Should().Be(HttpStatusCode.OK);
        await using (var stream = await app.App.OpenStreamAsync(_streamPath, viewer))
        {
            await stream.NextEventAsync("nodes");
        }

        foreach (var path in new[] { _nodesPath, _streamPath })
        {
            using var refused = await app.App.GetAsync(path, new Principal("nobody"));
            refused.StatusCode.Should().Be(HttpStatusCode.Forbidden, "{0} needs view", path);
            using var anonymous = await app.App.GetAsync(path);
            anonymous.StatusCode.Should().Be(HttpStatusCode.Unauthorized, "{0} challenges an anonymous caller", path);
        }
    }

    private static NodeSample Sample(
        string node, DateTimeOffset at, double cpu, long workingSet, long gcHeap, long queue, int inFlight, int? concurrency, double? utilisation) =>
        new()
        {
            Node = node,
            TakenAt = at,
            Cpu = cpu,
            WorkingSet = workingSet,
            GcHeap = gcHeap,
            ThreadPoolQueue = queue,
            InFlight = inFlight,
            Concurrency = concurrency,
            WorkerUtilisation = utilisation,
        };

    private static async Task WriteAsync(OverviewApp app, params NodeSample[] samples)
    {
        foreach (var sample in samples)
        {
            await app.Memory.WriteNodeSampleAsync(sample, Ct);
        }
    }

    private static async Task<(HttpStatusCode Status, string Body)> StatusAsync(OverviewApp app, string path)
    {
        using var response = await app.App.GetAsync(path);
        return (response.StatusCode, await response.Content.ReadAsStringAsync(Ct));
    }

    private static async Task<JsonElement> GetAsync(OverviewApp app) => await Json.ReadAsync(await app.App.GetAsync(_nodesPath));

    private static JsonElement Node(JsonElement list, string id) =>
        list.GetProperty("nodes").EnumerateArray().Should().ContainSingle(n => n.GetProperty("node").GetString() == id, "node {0} is listed", id).Subject;

    private static List<string?> Ids(JsonElement list) => [.. list.GetProperty("nodes").EnumerateArray().Select(n => n.GetProperty("node").GetString())];

    private static List<(string?, string?)> States(JsonElement list) =>
        [.. list.GetProperty("nodes").EnumerateArray()
            .Where(n => n.GetProperty("heartbeat").ValueKind != JsonValueKind.Null)
            .Select(n => (n.GetProperty("node").GetString(), n.GetProperty("heartbeat").GetProperty("state").GetString()))];

    private static void ShouldShow(JsonElement latest, NodeSample sample)
    {
        latest.GetProperty("takenAt").GetDateTimeOffset().Should().Be(sample.TakenAt);
        latest.GetProperty("cpu").GetDouble().Should().Be(sample.Cpu);
        latest.GetProperty("workingSet").GetInt64().Should().Be(sample.WorkingSet);
        latest.GetProperty("gcHeap").GetInt64().Should().Be(sample.GcHeap);
        latest.GetProperty("threadPoolQueue").GetInt64().Should().Be(sample.ThreadPoolQueue);
        latest.GetProperty("inFlight").GetInt32().Should().Be(sample.InFlight);
        Optional(latest.GetProperty("concurrency"), e => e.GetInt32()).Should().Be(sample.Concurrency);
        Optional(latest.GetProperty("workerUtilisation"), e => e.GetDouble()).Should().Be(sample.WorkerUtilisation);
    }

    private static T? Optional<T>(JsonElement element, Func<JsonElement, T> read) where T : struct =>
        element.ValueKind == JsonValueKind.Null ? null : read(element);
}
