using System.Globalization;
using Bellhop.Jobs;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Bellhop.Dashboard.Tests.Browser;

/// <summary>
/// What the dashboard renders from the overview the JSON API answers: on every page, the no-worker banner and its two
/// texts, which come and go without a reload; on the overview page, the counts, throughput, failures and worker nodes.
/// </summary>
public sealed class OverviewBrowserTests(BrowserFixture browser)
{
    private const string _noWorkerTitle = "No worker is running, so enqueued and scheduled jobs will not run.";

    private static readonly TimeSpan _nodeLostAfter = TimeSpan.FromMinutes(5);

    [Fact]
    [Trait("Req", "SCN-308")]
    [Trait("Req", "REQ-341")]
    [Trait("Req", "REQ-307")]
    public async Task TheOnlyWorkerStoppedTenMinutesAgo_ThreeJobsEnqueued_EveryPageShowsTheBannerWithWhenItWasLastSeen()
    {
        await using var host = await BrowserHost.StartAsync();
        await host.HeartbeatAsync();
        var lastSeen = (await host.Store.GetNodesAsync(TestContext.Current.CancellationToken)).Single().LastHeartbeatAt;
        host.Clock.Jump(TimeSpan.FromMinutes(10));
        for (var i = 0; i < 3; i++)
        {
            await host.InStateAsync(JobState.Enqueued);
        }

        await using var context = await browser.NewContextAsync();

        foreach (var url in await DashboardPages.DiscoverAsync(context, host.DashboardUrl))
        {
            var page = await context.NewPageAsync();
            await page.GotoAsync(url);

            await Expect(DashboardPages.Banner(page)).ToBeVisibleAsync(DashboardPages.Visible);
            (await DashboardPages.Banner(page).GetAttributeAsync("role")).Should().Be("alert", "assistive technology announces it");
            (await Title(page).InnerTextAsync()).Should().Be(_noWorkerTitle);
            (await page.GetByTestId("no-worker-detail").InnerTextAsync()).Should().Be(
                $"The last worker was seen at {lastSeen.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)} UTC.");
            await DashboardPages.LoadedAsync(page, "stream");
            if (await DashboardPages.Count(page, "enqueued").CountAsync() > 0)
            {
                await Expect(DashboardPages.Count(page, "enqueued")).ToHaveAttributeAsync("data-count", "3", DashboardPages.Attribute);
            }

            await page.CloseAsync();
        }

        foreach (var id in host.Store.ListJobs().Select(j => j.Id))
        {
            (await host.Store.GetJobAsync(id, TestContext.Current.CancellationToken))!.State.Should().Be(JobState.Enqueued, "no worker ran them");
        }
    }

    [Fact]
    [Trait("Req", "REQ-341")]
    public async Task NoWorkerEverConnected_TheBannerSaysSo_AndShowsNoTime()
    {
        await using var host = await BrowserHost.StartAsync();
        await using var context = await browser.NewContextAsync();

        foreach (var url in await DashboardPages.DiscoverAsync(context, host.DashboardUrl))
        {
            var page = await context.NewPageAsync();
            await page.GotoAsync(url);

            await Expect(DashboardPages.Banner(page)).ToBeVisibleAsync(DashboardPages.Visible);
            (await Title(page).InnerTextAsync()).Should().Be(_noWorkerTitle);
            (await page.GetByTestId("no-worker-detail").InnerTextAsync()).Should().Be("No worker has connected to this store.");
            (await DashboardPages.Banner(page).InnerTextAsync()).Should().NotMatchRegex(@"\d{4}-\d{2}-\d{2}|UTC");
            await page.CloseAsync();
        }
    }

    [Fact]
    [Trait("Req", "REQ-341")]
    [Trait("Req", "REQ-315")]
    public async Task TheBanner_ComesUpWithoutAReloadWhenTheHeartbeatAgesPastNodeLostAfter_AndGoesWhenAHeartbeatArrives()
    {
        await using var host = await BrowserHost.StartAsync();
        await host.HeartbeatAsync();
        await using var context = await browser.NewContextAsync();

        foreach (var url in await DashboardPages.DiscoverAsync(context, host.DashboardUrl))
        {
            // Only the overview page lists the nodes; the banner is the shell's, on every page.
            var overviewPage = IsOverviewPage(url);
            var page = await context.NewPageAsync();
            await page.GotoAsync(url);
            await DashboardPages.LoadedAsync(page, "stream");
            if (overviewPage)
            {
                await Expect(page.Locator("[data-node=worker-1][data-alive=true]")).ToBeVisibleAsync(DashboardPages.Visible);
            }

            await Expect(DashboardPages.Banner(page)).ToBeHiddenAsync();

            host.Clock.Jump(_nodeLostAfter);
            await Expect(DashboardPages.Banner(page)).ToBeVisibleAsync(DashboardPages.Visible);
            if (overviewPage)
            {
                await Expect(page.Locator("[data-node=worker-1][data-alive=false]")).ToBeVisibleAsync(DashboardPages.Visible);
            }

            await host.HeartbeatAsync();
            await Expect(DashboardPages.Banner(page)).ToBeHiddenAsync(new LocatorAssertionsToBeHiddenOptions { Timeout = DashboardPages.Timeout });
            if (overviewPage)
            {
                await Expect(page.Locator("[data-node=worker-1][data-alive=true]")).ToBeVisibleAsync(DashboardPages.Visible);
            }

            await page.CloseAsync();
        }
    }

    [Fact]
    [Trait("Req", "REQ-307")]
    public async Task TheOverviewPage_RendersTheOverviewTheApiAnswers_CountsThroughputFailuresAndALiveWorker()
    {
        await using var host = await BrowserHost.StartAsync();
        var states = Enum.GetValues<JobState>();
        for (var i = 0; i < states.Length; i++)
        {
            for (var n = 0; n <= i; n++)
            {
                await host.InStateAsync(states[i]);
            }
        }

        await host.HeartbeatAsync();
        var overview = await host.OverviewAsync();
        await using var context = await browser.NewContextAsync();
        var overviewPages = (await DashboardPages.DiscoverAsync(context, host.DashboardUrl)).Where(IsOverviewPage).ToList();
        overviewPages.Should().ContainSingle("the shell links to the overview");

        foreach (var url in overviewPages)
        {
            var page = await context.NewPageAsync();
            await page.GotoAsync(url);
            await DashboardPages.LoadedAsync(page, "stream");

            foreach (var state in states)
            {
                var name = DashboardPages.Name(state);
                var count = overview.GetProperty("counts").GetProperty(name).GetInt64().ToString(CultureInfo.InvariantCulture);
                await Expect(DashboardPages.Count(page, name)).ToHaveAttributeAsync("data-count", count, DashboardPages.Attribute);
                (await DashboardPages.Count(page, name).InnerTextAsync()).Should().Be(count, "the card shows its count");
            }

            var recent = overview.GetProperty("recent");
            (await page.GetByTestId("throughput").Locator("[data-count]").GetAttributeAsync("data-count"))
                .Should().Be(recent.GetProperty("succeeded").GetInt64().ToString(CultureInfo.InvariantCulture));
            (await page.GetByTestId("failures").Locator("[data-count]").GetAttributeAsync("data-count"))
                .Should().Be(recent.GetProperty("failedAttempts").GetInt64().ToString(CultureInfo.InvariantCulture));
            await Expect(page.GetByTestId("nodes").Locator("[data-node=worker-1][data-alive=true]")).ToBeVisibleAsync(DashboardPages.Visible);
            await Expect(DashboardPages.Banner(page)).ToBeHiddenAsync();
            await page.CloseAsync();
        }
    }

    private static ILocator Title(IPage page) => DashboardPages.Banner(page).Locator("[data-slot=alert-title]");

    private static bool IsOverviewPage(string url) => new Uri(url).Fragment is "" or "#/";
}
