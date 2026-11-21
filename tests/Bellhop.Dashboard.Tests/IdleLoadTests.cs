using System.Net;
using Bellhop.Tests.TestSupport;
using Microsoft.AspNetCore.Builder;

namespace Bellhop.Dashboard.Tests;

/// <summary>
/// The store load the dashboard adds while nobody views it, counted at the in-memory store over a window of many
/// PollIntervals on the fake clock. Only the dashboard reads job counts; node records it shares with the core, so
/// those are compared with the same host without the dashboard mapped.
/// </summary>
public sealed class IdleLoadTests
{
    private const int PollIntervalsInTheWindow = 50;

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

        (app.Store.JobCountReads, app.Store.NodeReads).Should().Be((0, 0), "a page reads the store only through the overview and the stream");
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

    /// <summary>Moves the apps' clocks through many PollIntervals, letting their background work run after each.</summary>
    private static async Task RunWindowAsync(params OverviewApp[] apps)
    {
        for (var i = 0; i < PollIntervalsInTheWindow; i++)
        {
            foreach (var app in apps)
            {
                app.Clock.Advance(app.PollInterval);
            }

            await Task.Delay(1, TestContext.Current.CancellationToken);
        }
    }
}
