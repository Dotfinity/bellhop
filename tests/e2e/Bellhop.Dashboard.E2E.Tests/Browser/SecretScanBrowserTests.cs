using System.Collections.Concurrent;
using Bellhop.Tests.TestSupport;
using Microsoft.Playwright;

namespace Bellhop.Dashboard.Tests.Browser;

/// <summary>
/// No page, a job's detail page included, shows a secret: the rendered page, every response body the browser received
/// and every stream event it read are scanned for the canary secrets the host is configured with, as is everything the
/// host logged and sent.
/// </summary>
public sealed class SecretScanBrowserTests(BrowserFixture browser)
{
    // Records each stream event's data as the page receives it, and its name: the overview stream's, a job's and the nodes'.
    private const string _recordStreamEvents =
        """
        window.__streamData = [];
        window.__streamNames = [];
        const Native = window.EventSource;
        window.EventSource = class extends Native {
          constructor(...args) {
            super(...args);
            for (const name of ["overview", "job", "log", "nodes"]) {
              this.addEventListener(name, e => {
                window.__streamData.push(e.data);
                window.__streamNames.push(name);
              });
            }
          }
        };
        """;

    [Fact]
    [Trait("Req", "NFR-41")]
    public async Task NoPageNoResponseAndNoStreamEvent_ContainsASecret()
    {
        await using var host = await BrowserHost.StartAsync();
        await host.HeartbeatAsync();
        await using var context = await browser.NewContextAsync();
        await context.AddInitScriptAsync(_recordStreamEvents);
        var findings = new ConcurrentQueue<string>();
        var bodies = new ConcurrentQueue<Task>();
        context.Response += (_, response) =>
        {
            if (!DashboardPages.IsEvents(response.Url) && !DashboardPages.IsJobEvents(response.Url) && !DashboardPages.IsNodeEvents(response.Url))
            {
                bodies.Enqueue(ScanAsync(response, findings));
            }
        };

        var scanned = 0;
        foreach (var url in await DashboardPages.CheckedAsync(context, host, host.DashboardUrl))
        {
            var page = await context.NewPageAsync();
            await page.GotoAsync(url);
            await DashboardPages.LoadedAsync(page, "stream");
            await (await DashboardPages.ChangeAsync(page, host))();

            SecretScan.Scan(await page.ContentAsync(), $"The page {url}", findings);
            SecretScan.Scan(await page.Locator("body").InnerTextAsync(), $"The text of {url}", findings);
            // What the page shows can change before the stream's update arrives: the launch page re-reads its launches at
            // once, while the overview stream sends the job the launch enqueued at its next poll.
            await page.WaitForFunctionAsync("() => window.__streamData.length >= 2", null, new() { Timeout = DashboardPages.Timeout });
            var events = await page.EvaluateAsync<string[]>("window.__streamData");
            events.Should().HaveCountGreaterThanOrEqualTo(2, "{0} read the first overview and the update", url);
            foreach (var data in events)
            {
                SecretScan.Scan(data, $"A stream event of {url}", findings);
            }

            if (await DashboardPages.Detail(page).CountAsync() > 0)
            {
                (await page.EvaluateAsync<string[]>("window.__streamNames")).Should().Contain(["job", "log"], "the job's page read its job's stream");
            }

            scanned += events.Length;
            await page.CloseAsync();
        }

        await Task.WhenAll(bodies);
        bodies.Should().HaveCountGreaterThanOrEqualTo(4, "the pages, their script, styles and icon were received");
        scanned.Should().BeGreaterThan(0);
        findings.Should().BeEmpty();
        await context.CloseAsync();
        await host.DisposeAsync();
        host.Findings.Should().BeEmpty("nothing the host logged or sent contains a secret");
    }

    private static async Task ScanAsync(IResponse response, ConcurrentQueue<string> findings)
    {
        try
        {
            SecretScan.Scan(await response.TextAsync(), $"The response to {response.Url}", findings);
        }
        catch (PlaywrightException)
        {
            // A redirect or a request the page cancelled has no body to read.
        }
    }
}
