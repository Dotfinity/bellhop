using Bellhop.Jobs;
using Bellhop.Storage;
using Bellhop.Throttling;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Bellhop.Dashboard.Tests.Browser;

/// <summary>
/// The throttles page in a browser: a key's limit, holders, waiting count and longest wait; a listed key's Max changed
/// from its row, a refused value shown with the server's reason, and a rate limit set for a key the page does not list.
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
}
