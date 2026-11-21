using System.Collections.Concurrent;
using Bellhop.Jobs;
using Microsoft.Playwright;

namespace Bellhop.Dashboard.Tests.Browser;

/// <summary>
/// Every page works under <c>Content-Security-Policy: script-src 'self'</c>, which the host adds to every response:
/// it loads, updates live, and the browser reports no violation.
/// </summary>
public sealed class ContentSecurityPolicyBrowserTests(BrowserFixture browser)
{
    private const string CollectViolations =
        """
        window.__cspViolations = [];
        document.addEventListener("securitypolicyviolation", e => window.__cspViolations.push(e.violatedDirective + " " + e.blockedURI));
        """;

    [Fact]
    [Trait("Req", "NFR-42")]
    [Trait("Req", "REQ-315")]
    public async Task UnderScriptSrcSelf_EveryPageLoadsAndUpdates_WithNoViolation()
    {
        await using var host = await BrowserHost.StartAsync();
        await using var context = await browser.NewContextAsync();
        await context.AddInitScriptAsync(CollectViolations);

        foreach (var url in await DashboardPages.DiscoverAsync(context, host.DashboardUrl))
        {
            var page = await context.NewPageAsync();
            var errors = new ConcurrentQueue<string>();
            page.Console += (_, message) =>
            {
                if (message.Type == "error")
                {
                    errors.Enqueue(message.Text);
                }
            };
            page.PageError += (_, error) => errors.Enqueue(error);

            var response = await page.GotoAsync(url);
            response!.Headers["content-security-policy"].Should().Contain(BrowserHost.ScriptPolicy, "the test host's policy is in force");
            await DashboardPages.LoadedAsync(page, "stream");
            await host.InStateAsync(JobState.Enqueued);
            await DashboardPages.ShowsAsync(page, host.Store, JobState.Enqueued);

            (await page.EvaluateAsync<string[]>("window.__cspViolations")).Should().BeEmpty("no inline script or other blocked resource");
            errors.Should().BeEmpty();
            await page.CloseAsync();
        }
    }

    [Fact]
    [Trait("Req", "NFR-42")]
    public async Task AnInlineScript_IsBlockedAndReported_SoTheCheckAboveCanFail()
    {
        await using var host = await BrowserHost.StartAsync();
        await using var context = await browser.NewContextAsync();
        await context.AddInitScriptAsync(CollectViolations);
        var page = await context.NewPageAsync();
        await page.GotoAsync(host.DashboardUrl.ToString());
        await DashboardPages.LoadedAsync(page, "stream");

        await page.EvaluateAsync("document.body.append(Object.assign(document.createElement('script'), { textContent: 'window.__inlineRan = true' }))");

        await page.WaitForFunctionAsync("window.__cspViolations.length > 0", null, new PageWaitForFunctionOptions { Timeout = DashboardPages.Timeout });
        (await page.EvaluateAsync<bool>("window.__inlineRan === true")).Should().BeFalse();
        (await page.EvaluateAsync<string[]>("window.__cspViolations")).Should().Contain(v => v.StartsWith("script-src", StringComparison.Ordinal));
    }
}
