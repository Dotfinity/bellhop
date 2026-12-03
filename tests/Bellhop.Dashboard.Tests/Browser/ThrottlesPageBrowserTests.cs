using Bellhop.Jobs;
using Bellhop.Storage;
using Bellhop.Tests.TestSupport;
using Bellhop.Throttling;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Bellhop.Dashboard.Tests.Browser;

/// <summary>
/// The throttles page in a browser: a key's limit, holders, waiting count and longest wait; a listed key's Max changed
/// from its row, a refused value shown with the server's reason, and a rate limit set for a key the page does not list;
/// and the list read again as the overview changes, at most once every 15 seconds.
/// </summary>
public sealed class ThrottlesPageBrowserTests(BrowserFixture browser)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "REQ-327")]
    [Trait("Req", "REQ-158")]
    public async Task AKeysRow_ShowsItsLimitHoldersAndWaiting_AndItsMaxIsChangedFromTheRow_WhileAValueTheServerRefusesChangesNothing()
    {
        await using var host = await BrowserHost.StartAsync();
        (await host.Store.SetConcurrencyKeyMaxAsync("k", 2, Ct)).Should().BeTrue();
        var holders = new List<string>();
        for (var i = 0; i < 5; i++)
        {
            var id = (await host.Store.CreateJobAsync(new NewJob("PlainJob", "{}", "throttled", concurrencyKey: "k"), "client", Ct)).JobId;
            if (i < 2)
            {
                (await host.Store.ClaimJobByIdAsync(id, "node-a", TimeSpan.FromHours(1), Ct)).Outcome.Should().Be(JobClaimByIdOutcome.Claimed);
                holders.Add(id.Value);
            }
        }

        await using var context = await browser.NewContextAsync();
        var page = await context.NewPageAsync();
        await page.GotoAsync(host.DashboardUrl + "#/throttles");
        var row = page.Locator("tr[data-throttle-key='k']");

        await Expect(row.Locator("[data-max]")).ToHaveAttributeAsync("data-max", "2", DashboardPages.Attribute);
        await Expect(row.Locator("[data-running]")).ToHaveAttributeAsync("data-running", "2");
        await Expect(row.Locator("[data-waiting]")).ToHaveAttributeAsync("data-waiting", "3");
        await Expect(row.Locator("[data-waiting-since]")).Not.ToHaveAttributeAsync("data-waiting-since", "");
        (await row.GetByTestId("holders").Locator("a").AllTextContentsAsync()).Should().BeEquivalentTo(holders, "each holder links to its job");

        await row.GetByRole(AriaRole.Button, new LocatorGetByRoleOptions { Name = "Change limits of key k" }).ClickAsync();
        var forms = page.Locator("tr[data-limits-of='k']");
        await forms.GetByLabel("Concurrency Max", new LocatorGetByLabelOptions { Exact = true }).FillAsync("0");
        await forms.GetByRole(AriaRole.Button, new LocatorGetByRoleOptions { Name = "Save Max of key k" }).ClickAsync();

        await Expect(forms.GetByTestId("action-error")).ToContainTextAsync("max", new LocatorAssertionsToContainTextOptions { Timeout = DashboardPages.Timeout });
        (await host.Store.GetThrottlesAsync(Ct)).Single(t => t.Key == "k").ConcurrencyKeyMax.Should().Be(2, "a refused value changes nothing");

        await forms.GetByLabel("Concurrency Max", new LocatorGetByLabelOptions { Exact = true }).FillAsync("3");
        await forms.GetByRole(AriaRole.Button, new LocatorGetByRoleOptions { Name = "Save Max of key k" }).ClickAsync();

        await Expect(forms.GetByTestId("action-result")).ToHaveTextAsync("Set the Max of k to 3.", new LocatorAssertionsToHaveTextOptions { Timeout = DashboardPages.Timeout });
        (await host.Store.GetThrottlesAsync(Ct)).Single(t => t.Key == "k").ConcurrencyKeyMax.Should().Be(3);
        await Expect(row.Locator("[data-max]")).ToHaveAttributeAsync("data-max", "3", DashboardPages.Attribute);
    }

    [Fact]
    [Trait("Req", "REQ-327")]
    [Trait("Req", "INV-109")]
    public async Task ARateLimitSetForAKeyThePageDoesNotList_IsStored_AndTheKeyIsListedWithIt()
    {
        await using var host = await BrowserHost.StartAsync();
        await using var context = await browser.NewContextAsync();
        var page = await context.NewPageAsync();
        await page.GotoAsync(host.DashboardUrl + "#/throttles");
        var other = page.GetByTestId("other-key");

        await other.GetByLabel("Key", new LocatorGetByLabelOptions { Exact = true }).FillAsync("mail");
        await other.GetByLabel("Starts per window", new LocatorGetByLabelOptions { Exact = true }).FillAsync("10");
        await other.GetByLabel("Window", new LocatorGetByLabelOptions { Exact = true }).FillAsync("00:01:00");
        await other.GetByLabel("Windows", new LocatorGetByLabelOptions { Exact = true }).SelectOptionAsync("sliding");
        await other.GetByRole(AriaRole.Button, new LocatorGetByRoleOptions { Name = "Save rate limit of the key" }).ClickAsync();

        await Expect(other.GetByTestId("action-result")).ToHaveTextAsync("Set the rate limit of mail.", new LocatorAssertionsToHaveTextOptions { Timeout = DashboardPages.Timeout });
        (await host.Store.GetThrottlesAsync(Ct)).Should().ContainSingle(t => t.Key == "mail")
            .Which.RateLimit.Should().Be(new RateLimit(10, TimeSpan.FromMinutes(1), RateLimitWindow.Sliding));
        await Expect(page.Locator("tr[data-throttle-key='mail'] [data-rate-limit]")).ToHaveAttributeAsync("data-rate-limit", "10/00:01:00/sliding", DashboardPages.Attribute);
    }

    [Fact]
    [Trait("Req", "REQ-327")]
    public async Task TheList_IsReadAgainAsTheOverviewChanges_AtMostOnceEveryFifteenSeconds()
    {
        await using var host = await BrowserHost.StartAsync();
        await using var context = await browser.NewContextAsync();

        // Polling, so every overview the page takes is a response the test sees.
        await context.RouteAsync("**/api/events", route => route.AbortAsync());
        var page = await context.NewPageAsync();
        await page.Clock.InstallAsync();
        var keyReads = 0;
        var overviews = 0;
        page.Request += (_, request) =>
        {
            if (request.Method == "GET" && new Uri(request.Url).AbsolutePath.EndsWith("/api/throttles", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref keyReads);
            }
        };
        page.Response += (_, response) =>
        {
            if (DashboardPages.IsOverview(response.Url) && response.Status == 200)
            {
                Interlocked.Increment(ref overviews);
            }
        };
        await page.GotoAsync(host.DashboardUrl + "#/throttles");
        await Expect(DashboardPages.Throttles(page)).ToBeVisibleAsync(DashboardPages.Visible);

        // From here the page's time moves only as the test moves it, half a second at a time until the page polls.
        await page.Clock.PauseAtAsync(DateTime.UtcNow.AddSeconds(1));
        async Task PollAsync()
        {
            var polled = Volatile.Read(ref overviews);
            for (var step = 0; Volatile.Read(ref overviews) == polled; step++)
            {
                step.Should().BeLessThan(200, "the page polls every 2 s of its time");
                await page.Clock.RunForAsync(500);
                await Task.Delay(20, Ct);
            }

            await page.Clock.RunForAsync(500);
        }

        // The page has taken in the overview and read the keys for it before anything changes.
        await PollAsync();
        await PollAsync();

        // The first change the overview shows is read at once. The second overview after a change was read after it, so
        // the page has the changed counts.
        (await host.Store.SetConcurrencyKeyMaxAsync("first", 2, Ct)).Should().BeTrue();
        await host.InStateAsync(JobState.Enqueued);
        await PollAsync();
        await PollAsync();
        await Expect(page.Locator("tr[data-throttle-key='first']")).ToBeVisibleAsync(DashboardPages.Visible);
        await PollAsync();
        var read = Volatile.Read(ref keyReads);

        // A second change, taken in by the page within 15 s of its time after the first, waits for the interval's end:
        // by the third overview after it, a read the change caused at once would have been sent.
        (await host.Store.SetConcurrencyKeyMaxAsync("second", 2, Ct)).Should().BeTrue();
        await host.InStateAsync(JobState.Enqueued);
        await PollAsync();
        await PollAsync();
        await PollAsync();
        Volatile.Read(ref keyReads).Should().Be(read, "a change within 15 s of the last read for one waits");
        await Expect(page.Locator("tr[data-throttle-key='second']")).ToHaveCountAsync(0);

        await page.Clock.FastForwardAsync("00:15");

        await Expect(page.Locator("tr[data-throttle-key='second']")).ToBeVisibleAsync(DashboardPages.Visible);
        Volatile.Read(ref keyReads).Should().Be(read + 1, "the waiting change is read once, when the interval ends");
    }
}
