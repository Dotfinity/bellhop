using System.Collections.Concurrent;
using Bellhop.Jobs;
using Microsoft.Playwright;

namespace Bellhop.Dashboard.Tests.Browser;

/// <summary>
/// The live-update checks every page passes, shared by the tests that run them directly and under each proxy set-up:
/// a job's state changes in the store while the page is open, and the page shows it without a reload.
/// </summary>
internal static class LiveUpdates
{
    /// <summary>
    /// Every page, reached from <paramref name="entry"/>, shows the change over the stream: the update arrives on a
    /// text/event-stream response from the dashboard's api/events, the shell says stream, and it never polls.
    /// </summary>
    public static async Task ArriveOnTheStreamAsync(IBrowserContext context, BrowserHost host, Uri entry)
    {
        foreach (var url in await DashboardPages.DiscoverAsync(context, entry))
        {
            var page = await context.NewPageAsync();
            var streams = new ConcurrentQueue<IResponse>();
            var polls = new ConcurrentQueue<string>();
            page.Response += (_, response) =>
            {
                if (DashboardPages.IsEvents(response.Url))
                {
                    streams.Enqueue(response);
                }
            };
            page.Request += (_, request) =>
            {
                if (DashboardPages.IsOverview(request.Url))
                {
                    polls.Enqueue(request.Url);
                }
            };
            var navigations = 0;
            page.FrameNavigated += (_, frame) =>
            {
                if (frame == page.MainFrame)
                {
                    Interlocked.Increment(ref navigations);
                }
            };

            await page.GotoAsync(url);
            await DashboardPages.LoadedAsync(page, "stream");
            await host.InStateAsync(JobState.Enqueued);
            await DashboardPages.ShowsAsync(page, host.Store, JobState.Enqueued);

            streams.Should().NotBeEmpty("a stream carries the page's updates");
            foreach (var stream in streams)
            {
                stream.Status.Should().Be(200);
                stream.Headers["content-type"].Should().Be("text/event-stream");
                new Uri(stream.Url).AbsolutePath.Should().StartWith(new Uri(url).AbsolutePath, "the stream is under the dashboard's path");
            }

            polls.Should().BeEmpty("the update came on the stream, not by polling");
            navigations.Should().Be(1, "the page was not reloaded");
            await page.CloseAsync();
        }
    }

    /// <summary>
    /// Every page, reached from <paramref name="entry"/> with the stream made unavailable by the caller, shows the change
    /// by polling the dashboard's api/overview, and the shell says polling.
    /// </summary>
    public static async Task ArriveByPollingAsync(IBrowserContext context, BrowserHost host, Uri entry)
    {
        foreach (var url in await DashboardPages.DiscoverAsync(context, entry))
        {
            var page = await context.NewPageAsync();
            await page.GotoAsync(url);
            await DashboardPages.LoadedAsync(page, "polling");

            await host.InStateAsync(JobState.Enqueued);
            var poll = await page.WaitForResponseAsync(
                r => DashboardPages.IsOverview(r.Url) && r.Status == 200,
                new PageWaitForResponseOptions { Timeout = DashboardPages.Timeout });
            await DashboardPages.ShowsAsync(page, host.Store, JobState.Enqueued);

            poll.Headers["content-type"].Should().StartWith("application/json");
            await page.CloseAsync();
        }
    }
}
