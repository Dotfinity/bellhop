using System.Collections.Concurrent;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Bellhop.Dashboard.Tests.Browser;

/// <summary>
/// With the browser's network limited to the host, every page loads completely: everything it uses is embedded in the
/// package and served by the host, and nothing is fetched from a CDN or any other origin.
/// </summary>
public sealed class HostOnlyNetworkBrowserTests(BrowserFixture browser)
{
    [Fact]
    [Trait("Req", "TECH-91")]
    [Trait("Req", "TECH-93")]
    public async Task WithTheNetworkLimitedToTheHost_EveryPageLoadsCompletely_AndNoRequestGoesElsewhere()
    {
        await using var host = await BrowserHost.StartAsync();
        await using var context = await browser.NewContextAsync();
        var origin = host.Address.GetLeftPart(UriPartial.Authority);
        var elsewhere = new ConcurrentQueue<string>();
        var requested = new ConcurrentQueue<string>();
        await context.RouteAsync("**/*", async route =>
        {
            var url = route.Request.Url;
            requested.Enqueue(url);
            if (new Uri(url).GetLeftPart(UriPartial.Authority) != origin)
            {
                elsewhere.Enqueue(url);
                await route.AbortAsync("blockedbyclient");
                return;
            }

            await route.ContinueAsync();
        });

        foreach (var url in await DashboardPages.DiscoverAsync(context, host.DashboardUrl))
        {
            var page = await context.NewPageAsync();
            var failed = new ConcurrentQueue<string>();
            page.RequestFailed += (_, request) => failed.Enqueue($"{request.Url} ({request.Failure})");
            page.Request += (_, request) =>
            {
                if (!request.Url.StartsWith(origin + "/", StringComparison.Ordinal) && !request.Url.StartsWith("data:", StringComparison.Ordinal))
                {
                    elsewhere.Enqueue(request.Url);
                }
            };

            // Load, not network idle: the open event stream keeps the network busy for as long as the page is open.
            await page.GotoAsync(url, new PageGotoOptions { WaitUntil = WaitUntilState.Load });
            await DashboardPages.LoadedAsync(page, "stream");
            await Expect(page.Locator("nav a").First).ToBeVisibleAsync();

            // The style sheet loaded too: an unstyled page would still render its counts.
            (await page.EvaluateAsync<int>("[...document.styleSheets].reduce((n, s) => n + s.cssRules.length, 0)")).Should().BeGreaterThan(0);
            failed.Should().BeEmpty("every request the page made was answered");
            await page.CloseAsync();
        }

        requested.Should().NotBeEmpty("the routes saw the pages' requests");
        elsewhere.Should().BeEmpty("the dashboard loads nothing from another origin");
    }
}
