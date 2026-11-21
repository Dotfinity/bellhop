using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Bellhop.Dashboard.Tests.Browser;

/// <summary>
/// The dashboard behind a reverse proxy, under UsePathBase, in an IIS virtual directory and behind Azure Front Door,
/// with nothing added to the host but the standard forwarded-headers middleware (or the path base itself): the redirect
/// to the page lands under the prefix, the shell's links resolve under it and load, and live updates arrive, on the
/// stream and, when the stream fails, by polling.
/// </summary>
public sealed class HostingSetupBrowserTests(BrowserFixture browser)
{
    public static TheoryData<string> Setups => new(HostingSetup.Names);

    [Theory]
    [MemberData(nameof(Setups))]
    [Trait("Req", "NFR-47")]
    [Trait("Req", "TECH-91")]
    public async Task TheRedirectToThePage_AndEveryLinkOfTheShell_ResolveUnderThePrefix_AndLoad(string setup)
    {
        await using var hosting = await HostingSetup.StartAsync(setup);
        await using var context = await browser.NewContextAsync();
        var page = await context.NewPageAsync();

        var response = await page.GotoAsync(hosting.EntryWithoutSlash.ToString());

        page.Url.Should().Be(hosting.Entry.ToString(), "the redirect from the path without its slash lands on the page under the prefix");
        response!.Status.Should().Be(200);
        await DashboardPages.LoadedAsync(page, "stream");

        var links = await DashboardPages.DiscoverAsync(context, hosting.Entry);
        foreach (var link in links)
        {
            link.Should().StartWith(hosting.Entry.ToString(), "a link of the shell stays under the prefix");
            var linked = await context.NewPageAsync();
            (await linked.GotoAsync(link))!.Status.Should().Be(200);
            await DashboardPages.LoadedAsync(linked, "stream");
            await Expect(linked.Locator("nav a").First).ToBeVisibleAsync();
            await linked.CloseAsync();
        }
    }

    [Theory]
    [MemberData(nameof(Setups))]
    [Trait("Req", "NFR-47")]
    [Trait("Req", "REQ-315")]
    [Trait("Req", "TECH-89")]
    public async Task LiveUpdates_ArriveOnTheStream_ThroughTheSetup(string setup)
    {
        await using var hosting = await HostingSetup.StartAsync(setup);
        await using var context = await browser.NewContextAsync();

        await LiveUpdates.ArriveOnTheStreamAsync(context, hosting.Host, hosting.Entry);
    }

    [Theory]
    [MemberData(nameof(Setups))]
    [Trait("Req", "NFR-47")]
    [Trait("Req", "REQ-315")]
    public async Task WhenTheStreamFails_LiveUpdatesArriveByPolling_ThroughTheSetup(string setup)
    {
        await using var hosting = await HostingSetup.StartAsync(setup);
        await using var context = await browser.NewContextAsync();
        await context.RouteAsync("**/api/events", route => route.AbortAsync());

        await LiveUpdates.ArriveByPollingAsync(context, hosting.Host, hosting.Entry);
    }
}
