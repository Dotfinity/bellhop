using System.Net;
using Bellhop.Jobs;
using Bellhop.Nodes;
using Bellhop.Tests.TestSupport;
using Microsoft.AspNetCore.Builder;

namespace Bellhop.Dashboard.Tests.Endpoints;

/// <summary>
/// The store load the dashboard adds while nobody views it, counted at the in-memory store over a window of many
/// PollIntervals on the fake clock. Only the dashboard reads job counts and node samples; node records it shares with
/// the core, so those are compared with the same host without the dashboard mapped, as are the samples every running
/// node writes, which are the node's load rather than the dashboard's.
/// </summary>
public sealed class IdleLoadTests
{
    private const int _pollIntervalsInTheWindow = 50;

    public static TheoryData<string> Registrations => ["client", "worker"];

    [Theory]
    [MemberData(nameof(Registrations))]
    [Trait("Req", "NFR-11")]
    public async Task TheDashboardMappedWithNothingOpen_AddsNoStoreRead(string registration)
    {
        Action<BellhopBuilder> register = registration == "worker" ? b => b.AddWorker() : b => b.AddClient();
        await using var unmapped = await OverviewApp.StartAsync(register, mapped: false);
        await using var mapped = await OverviewApp.StartAsync(register);
        if (registration == "worker")
        {
            await Eventually.Async(() => mapped.Store.HeartbeatCalls >= 1 && unmapped.Store.HeartbeatCalls >= 1, "both workers are running");
        }

        await RunWindowAsync(unmapped, mapped);

        mapped.Store.JobCountReads.Should().Be(0, "no dashboard page or stream is open");
        unmapped.Store.JobCountReads.Should().Be(0);
        mapped.Store.NodeReads.Should().Be(0, "the dashboard adds no node read of its own, and nothing else on these nodes reads them");
        unmapped.Store.NodeReads.Should().Be(0);
        mapped.Store.JobReads.Should().Be(0, "no jobs list or job detail is requested");
        unmapped.Store.JobReads.Should().Be(0);
        (mapped.Store.SampleReads, unmapped.Store.SampleReads).Should().Be((0, 0), "no nodes page or stream is open");
        unmapped.Store.SampleWrites.Should().BePositive("every running node samples itself, so the window covers its writes");
        mapped.Store.SampleWrites.Should().Be(unmapped.Store.SampleWrites, "mapping the dashboard adds no sample write");
    }

    [Fact]
    [Trait("Req", "NFR-11")]
    [Trait("Req", "TECH-91")]
    public async Task ThePageItsAssetsAndTheAccessRead_ReadNothingFromTheStore()
    {
        await using var app = await OverviewApp.StartAsync(b => b.AddClient());

        foreach (var path in DashboardAssetTests.ServedPaths().Append(TestApp.Path + "/api/access").Append(TestApp.Path + "/api/openapi.json"))
        {
            (await app.App.GetAsync(path)).StatusCode.Should().Be(HttpStatusCode.OK, path);
        }

        await RunWindowAsync(app);

        (app.Store.JobCountReads, app.Store.NodeReads, app.Store.JobReads, app.Store.SampleReads).Should().Be(
            (0, 0, 0, 0), "a page reads the store only through the JSON API's reads and the stream");
    }

    [Fact]
    [Trait("Req", "NFR-11")]
    [Trait("Req", "REQ-308")]
    [Trait("Req", "REQ-309")]
    public async Task TheJobsListAndAJobsDetail_ReadTheStoreOnlyForTheirRequest()
    {
        await using var app = await OverviewApp.StartAsync(b => b.AddClient());
        var id = await app.InStateAsync(JobState.Enqueued);

        (await app.App.GetAsync(TestApp.Path + "/api/jobs")).StatusCode.Should().Be(HttpStatusCode.OK);
        app.Store.JobReads.Should().Be(1, "the list is one read");
        (await app.App.GetAsync(TestApp.Path + "/api/jobs/" + id.Value)).StatusCode.Should().Be(HttpStatusCode.OK);
        app.Store.JobReads.Should().Be(4, "the detail reads the job, its history and its children");
        await RunWindowAsync(app);

        (app.Store.JobReads, app.Store.JobCountReads, app.Store.NodeReads).Should().Be((4, 0, 0), "nothing reads the store after the requests are answered");
    }

    public static TheoryData<string> Closes => ["closed by the client", "connection lost"];

    [Theory]
    [MemberData(nameof(Closes))]
    [Trait("Req", "NFR-11")]
    [Trait("Req", "REQ-315")]
    public async Task AnOpenStream_ReadsTheStore_AndOnceTheServerSeesItClosed_NothingDoes(string close)
    {
        var requests = new InFlightRequests();
        await using var app = await OverviewApp.StartAsync(b => b.AddClient(), pipeline: a => a.Use(requests.CountAsync));
        var stream = await app.OpenStreamAsync();
        await stream.NextOverviewAsync();
        app.Store.JobCountReads.Should().Be(1, "an open stream reads the overview at once");
        await Eventually.Async(() => app.Store.JobCountReads >= 3, "the stream checks the overview each PollInterval", meanwhile: () => app.Clock.Advance(app.PollInterval));

        if (close == "connection lost")
        {
            // As the server sees a killed browser's connection drop: the request is aborted, and the client never closes it.
            requests.Stream!.Abort();
        }
        else
        {
            await stream.DisposeAsync();
        }

        await Eventually.Async(() => requests.Count == 0, "the server sees the stream closed");
        var reads = app.Store.JobCountReads;
        await RunWindowAsync(app);

        app.Store.JobCountReads.Should().Be(reads, "nothing is open any more");
        await stream.DisposeAsync();
    }

    [Theory]
    [MemberData(nameof(Closes))]
    [Trait("Req", "NFR-11")]
    [Trait("Req", "REQ-316")]
    public async Task AnOpenJobStream_ReadsTheJobEachPollInterval_AndOnceTheServerSeesItClosed_NothingDoes(string close)
    {
        var requests = new InFlightRequests();
        await using var app = await OverviewApp.StartAsync(b => b.AddClient(), pipeline: a => a.Use(requests.CountAsync));
        var id = await app.InStateAsync(JobState.Enqueued);
        var stream = await app.App.OpenJobStreamAsync(id);
        await stream.NextEventAsync("job");
        await stream.NextEventAsync("log");
        var opened = app.Store.JobReads;
        opened.Should().Be(3, "the stream reads the job, its history and its children before it opens, as the detail does");
        await Eventually.Async(() => app.Store.JobReads >= opened + 6, "the stream reads the job again each PollInterval", meanwhile: () => app.Clock.Advance(app.PollInterval));
        requests.Stream!.Request.Path.Value.Should().EndWith($"/jobs/{id.Value}/events");

        if (close == "connection lost")
        {
            requests.Stream!.Abort();
        }
        else
        {
            await stream.DisposeAsync();
        }

        await Eventually.Async(() => requests.Count == 0, "the server sees the stream closed");
        var reads = app.Store.JobReads;
        await RunWindowAsync(app);

        app.Store.JobReads.Should().Be(reads, "nothing is open any more");
        app.Store.JobCountReads.Should().Be(0, "a job's page reads no overview of its own");
        await stream.DisposeAsync();
    }

    [Theory]
    [MemberData(nameof(Closes))]
    [Trait("Req", "NFR-11")]
    [Trait("Req", "REQ-313")]
    [Trait("Req", "REQ-315")]
    public async Task AnOpenNodesStream_ReadsTheNodesEachNodeSampleInterval_AndOnceTheServerSeesItClosed_NothingDoes(string close)
    {
        var requests = new InFlightRequests();
        await using var app = await OverviewApp.StartAsync(b => b.AddClient(), pipeline: a => a.Use(requests.CountAsync));

        // A worker's record, so the page has a node whose samples are read.
        await app.Memory.RecordHeartbeatAsync(new NodeHeartbeat("worker-1", []), TestContext.Current.CancellationToken);
        var stream = await app.App.OpenStreamAsync(TestApp.Path + "/api/nodes/events");
        await stream.NextEventAsync("nodes");
        (app.Store.SampleReads, app.Store.NodeReads).Should().Be((1, 1), "the stream reads the nodes and their samples before it opens");
        await Eventually.Async(
            () => app.Store.SampleReads >= 3, "the stream reads the nodes again each NodeSampleInterval", meanwhile: () => app.Clock.Advance(app.PollInterval));
        app.Store.NodeReads.Should().Be(app.Store.SampleReads, "each tick reads the node records and the samples once each");
        requests.Stream!.Request.Path.Value.Should().EndWith("/nodes/events");

        if (close == "connection lost")
        {
            requests.Stream!.Abort();
        }
        else
        {
            await stream.DisposeAsync();
        }

        await Eventually.Async(() => requests.Count == 0, "the server sees the stream closed");
        var (samples, nodes) = (app.Store.SampleReads, app.Store.NodeReads);
        await RunWindowAsync(app);

        (app.Store.SampleReads, app.Store.NodeReads).Should().Be((samples, nodes), "nothing is open any more");
        (app.Store.JobCountReads, app.Store.JobReads).Should().Be((0, 0), "the nodes page reads no overview or job of its own");
        await stream.DisposeAsync();
    }

    /// <summary>Moves the apps' clocks through many PollIntervals, letting their background work run after each.</summary>
    private static async Task RunWindowAsync(params OverviewApp[] apps)
    {
        for (var i = 0; i < _pollIntervalsInTheWindow; i++)
        {
            foreach (var app in apps)
            {
                app.Clock.Advance(app.PollInterval);
            }

            await Task.Delay(1, TestContext.Current.CancellationToken);
        }
    }
}
