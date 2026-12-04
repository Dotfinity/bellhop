using Bellhop.Nodes;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Bellhop.Dashboard.Tests.Browser;

/// <summary>
/// The nodes page in a browser: each node's row with its heartbeat and latest figures, its history chart, and a change
/// of its jobs in flight shown without a reload, over the page's stream or by polling where streams do not work.
/// </summary>
public sealed class NodesPageBrowserTests(BrowserFixture browser)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static TheoryData<string> Transports => ["stream", "polling"];

    [Theory]
    [MemberData(nameof(Transports))]
    [Trait("Req", "REQ-313")]
    [Trait("Req", "REQ-315")]
    public async Task EachNodesRow_ShowsItsHeartbeatAndFigures_AndAChangeOfJobsInFlightShowsWithoutAReload(string transport)
    {
        await using var host = await BrowserHost.StartAsync();
        var now = host.Clock.GetUtcNow();
        await host.Store.RecordHeartbeatAsync(new NodeHeartbeat("worker-a", []), Ct);
        await host.Store.RecordHeartbeatAsync(new NodeHeartbeat("worker-b", []), Ct);
        await WriteAsync(host, "worker-a", now.AddMinutes(-1), inFlight: 1, concurrency: 4, utilisation: 0.25);
        await WriteAsync(host, "worker-b", now.AddMinutes(-1), inFlight: 5, concurrency: 8, utilisation: 0.625);
        await using var context = await browser.NewContextAsync();
        if (transport == "polling")
        {
            await context.AddInitScriptAsync("delete window.EventSource;");
        }

        var page = await context.NewPageAsync();
        var navigations = 0;
        page.FrameNavigated += (_, frame) =>
        {
            if (frame == page.MainFrame)
            {
                Interlocked.Increment(ref navigations);
            }
        };
        await page.GotoAsync(host.DashboardUrl + "#/nodes");

        foreach (var (node, inFlight, concurrency, utilisation) in new[] { ("worker-a", "1", "4", "0.25"), ("worker-b", "5", "8", "0.625") })
        {
            await Expect(page.Locator($"tr[data-node='{node}'] [data-heartbeat]")).ToHaveAttributeAsync("data-heartbeat", "alive", DashboardPages.Attribute);
            await Expect(DashboardPages.Figure(page, node, "in-flight")).ToHaveAttributeAsync("data-value", inFlight);
            await Expect(DashboardPages.Figure(page, node, "concurrency")).ToHaveAttributeAsync("data-value", concurrency);
            await Expect(DashboardPages.Figure(page, node, "worker-utilisation")).ToHaveAttributeAsync("data-value", utilisation);
            await Expect(DashboardPages.Figure(page, node, "cpu")).ToHaveAttributeAsync("data-value", "0.5");
            await Expect(page.Locator($"[data-testid=node-history][data-node='{node}']")).ToHaveAttributeAsync("data-points", "1");
        }

        // The host's own node has the client only: it samples itself, and sends no heartbeat.
        var own = page.Locator("tr[data-worker=no]");
        await Expect(own).ToHaveCountAsync(1, new LocatorAssertionsToHaveCountOptions { Timeout = DashboardPages.Timeout });
        await Expect(own.Locator("[data-heartbeat]")).ToHaveAttributeAsync("data-heartbeat", "none");
        await Expect(own.Locator("[data-figure=concurrency]")).ToHaveAttributeAsync("data-value", "");

        // A minute is many one-second intervals: those figures are the node's last, not current. The host's own are fresh.
        await Expect(page.Locator("tr[data-node='worker-b']")).ToHaveAttributeAsync("data-stale", "yes");
        await Expect(own).ToHaveAttributeAsync("data-stale", "no", DashboardPages.Attribute);

        await WriteAsync(host, "worker-a", host.Clock.GetUtcNow(), inFlight: 3, concurrency: 4, utilisation: 0.75);

        await Expect(DashboardPages.Figure(page, "worker-a", "in-flight")).ToHaveAttributeAsync("data-value", "3", DashboardPages.Attribute);
        await Expect(DashboardPages.Figure(page, "worker-a", "worker-utilisation")).ToHaveAttributeAsync("data-value", "0.75");
        await Expect(DashboardPages.Figure(page, "worker-b", "in-flight")).ToHaveAttributeAsync("data-value", "5");
        navigations.Should().Be(1, "the page was not reloaded");
    }

    private static Task WriteAsync(BrowserHost host, string node, DateTimeOffset at, int inFlight, int concurrency, double utilisation) =>
        host.Store.WriteNodeSampleAsync(
            new NodeSample
            {
                Node = node,
                TakenAt = at,
                Cpu = 0.5,
                WorkingSet = 200 * 1024 * 1024,
                GcHeap = 50 * 1024 * 1024,
                ThreadPoolQueue = 2,
                InFlight = inFlight,
                Concurrency = concurrency,
                WorkerUtilisation = utilisation,
            },
            Ct);
}
