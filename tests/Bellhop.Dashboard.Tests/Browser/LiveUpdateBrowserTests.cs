using System.Collections.Concurrent;
using Bellhop.Jobs;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Bellhop.Dashboard.Tests.Browser;

/// <summary>
/// Every page updates live without a reload: over the Server-Sent Events stream under the dashboard path, or, where the
/// stream is unavailable, by polling the JSON API.
/// </summary>
public sealed class LiveUpdateBrowserTests(BrowserFixture browser)
{
    [Fact]
    [Trait("Req", "REQ-315")]
    [Trait("Req", "TECH-89")]
    public async Task OverTheStream_AStateChangeInTheStore_ShowsWithoutAReload()
    {
        await using var host = await BrowserHost.StartAsync();
        await using var context = await browser.NewContextAsync();

        await LiveUpdates.ArriveOnTheStreamAsync(context, host, host.DashboardUrl);
    }

    public static TheoryData<string> Unavailable => ["no EventSource", "stream aborted", "stream answers 500"];

    [Theory]
    [MemberData(nameof(Unavailable))]
    [Trait("Req", "REQ-315")]
    public async Task WhereTheStreamIsUnavailable_AStateChangeShowsByPolling(string why)
    {
        await using var host = await BrowserHost.StartAsync();
        await using var context = await browser.NewContextAsync();
        switch (why)
        {
            case "no EventSource":
                await context.AddInitScriptAsync("delete window.EventSource;");
                break;
            case "stream aborted":
                await context.RouteAsync("**/api/events", route => route.AbortAsync());
                break;
            default:
                await context.RouteAsync("**/api/events", route => route.FulfillAsync(new RouteFulfillOptions { Status = 500 }));
                break;
        }

        await LiveUpdates.ArriveByPollingAsync(context, host, host.DashboardUrl);
    }

    [Fact]
    [Trait("Req", "REQ-315")]
    public async Task WhenAProxyBuffersTheStreamSoNothingArrives_ThePageFallsBackToPolling()
    {
        await using var host = await BrowserHost.StartAsync();
        await using var context = await browser.NewContextAsync();

        // A buffering proxy holds the response back, so not a byte of it arrives.
        var held = new TaskCompletionSource();
        await context.RouteAsync("**/api/events", async _ => await held.Task);
        try
        {
            foreach (var url in await DashboardPages.DiscoverAsync(context, host.DashboardUrl))
            {
                var page = await context.NewPageAsync();

                // The page's clock, so its 10 s wait for a first event passes at once rather than in real time.
                await page.Clock.InstallAsync();
                await page.GotoAsync(url);
                await Expect(DashboardPages.Shell(page)).ToHaveAttributeAsync("data-transport", "connecting", DashboardPages.Attribute);

                await page.Clock.FastForwardAsync("00:11");
                await DashboardPages.LoadedAsync(page, "polling");
                await host.InStateAsync(JobState.Enqueued);
                await page.Clock.FastForwardAsync("00:02");

                await DashboardPages.ShowsAsync(page, host.Store, JobState.Enqueued);
                await page.CloseAsync();
            }
        }
        finally
        {
            held.SetResult();
        }
    }

    [Fact]
    [Trait("Req", "REQ-315")]
    public async Task WhenAStreamThatWorkedEnds_ThePageReconnects_StaysOnTheStream_AndStillUpdates()
    {
        await using var host = await BrowserHost.StartAsync();
        await using var context = await browser.NewContextAsync();

        foreach (var url in await DashboardPages.DiscoverAsync(context, host.DashboardUrl))
        {
            var page = await context.NewPageAsync();
            var overview = (await host.OverviewAsync()).GetRawText();
            var streamRequests = 0;
            var reconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var polls = new ConcurrentQueue<string>();
            page.Request += (_, request) =>
            {
                if (DashboardPages.IsOverview(request.Url))
                {
                    polls.Enqueue(request.Url);
                }
            };

            // The first stream is a short one that ends after its overview, as one at its lifetime does; the reconnect
            // reaches the server.
            await page.RouteAsync("**/api/events", async route =>
            {
                if (Interlocked.Increment(ref streamRequests) == 1)
                {
                    await route.FulfillAsync(new RouteFulfillOptions
                    {
                        Status = 200,
                        ContentType = "text/event-stream",
                        Body = $": open\nretry: 2000\n\nevent: overview\ndata: {overview}\n\n",
                    });
                    return;
                }

                reconnected.TrySetResult();
                await route.ContinueAsync();
            });

            await page.GotoAsync(url);
            await DashboardPages.LoadedAsync(page, "stream");
            await reconnected.Task.WaitAsync(TimeSpan.FromMilliseconds(DashboardPages.Timeout), TestContext.Current.CancellationToken);
            await host.InStateAsync(JobState.Enqueued);

            await DashboardPages.ShowsAsync(page, host.Store, JobState.Enqueued);
            await Expect(DashboardPages.Shell(page)).ToHaveAttributeAsync("data-transport", "stream");
            polls.Should().BeEmpty("a stream that worked and ended is reconnected, not replaced by polling");
            await page.CloseAsync();
        }
    }

    [Fact]
    [Trait("Req", "REQ-315")]
    public async Task WhenTheOverviewAnswers200WithALoginPage_ThePageSaysTheViewerIsSignedOut()
    {
        await using var host = await BrowserHost.StartAsync();
        await using var context = await browser.NewContextAsync();

        foreach (var url in await DashboardPages.DiscoverAsync(context, host.DashboardUrl))
        {
            var page = await context.NewPageAsync();
            await page.RouteAsync("**/api/events", route => route.AbortAsync());
            await page.RouteAsync("**/api/overview", route => route.FulfillAsync(new RouteFulfillOptions
            {
                Status = 200,
                ContentType = "text/html; charset=utf-8",
                Body = "<!doctype html><title>Sign in</title><form method=\"post\"></form>",
            }));

            await page.GotoAsync(url);

            await Expect(page.GetByTestId("update-error")).ToHaveTextAsync(
                "You are not allowed to view the dashboard any more; sign in again and reload the page.",
                new LocatorAssertionsToHaveTextOptions { Timeout = DashboardPages.Timeout });
            await Expect(DashboardPages.Shell(page)).ToHaveAttributeAsync("data-transport", "polling");
            await page.CloseAsync();
        }
    }
}
