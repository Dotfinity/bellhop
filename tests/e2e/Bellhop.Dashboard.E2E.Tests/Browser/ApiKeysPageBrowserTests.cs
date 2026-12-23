using System.Net;
using Bellhop.Dashboard.Security;
using Bellhop.Jobs;
using Bellhop.Storage.Conformance.Checks;
using Bellhop.Storage;
using Bellhop.Tests.TestSupport;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Bellhop.Dashboard.Tests.Browser;

/// <summary>
/// The API keys page in a browser: a key created from its form is shown once, works at once as a script presents it,
/// and is gone from the page after a reload, which lists only its record.
/// </summary>
public sealed class ApiKeysPageBrowserTests(BrowserFixture browser)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "REQ-337")]
    [Trait("Req", "NFR-41")]
    public async Task ACreatedKey_IsShownOnce_AuthenticatesAtOnce_AndAfterAReloadOnlyItsRecordIsListed()
    {
        await using var host = await BrowserHost.StartAsync(dashboard: d => d.RequireApiKey());
        await using var context = await browser.NewContextAsync();
        var page = await context.NewPageAsync();
        await page.GotoAsync(new Uri(host.DashboardUrl, "#/api-keys").ToString());
        await Expect(page.GetByTestId("api-keys-empty")).ToBeVisibleAsync(DashboardPages.Visible);

        await page.GetByLabel("Name").FillAsync("browser-script");
        await page.GetByLabel("Scope").SelectOptionAsync("operate");
        await page.GetByLabel("Expires", new PageGetByLabelOptions { Exact = true }).SelectOptionAsync("never");
        await page.GetByTestId("create-key").GetByRole(AriaRole.Button, new LocatorGetByRoleOptions { Name = "Create" }).ClickAsync();

        var shown = page.GetByTestId("new-key-value");
        await Expect(shown).ToHaveTextAsync(new System.Text.RegularExpressions.Regex("^bellhop_[0-9a-f]{64}$"), new LocatorAssertionsToHaveTextOptions { Timeout = DashboardPages.Visible.Timeout });
        var key = (await shown.TextContentAsync())!;
        ApiKeySecrets.Add(key);
        var record = (await host.Store.AllApiKeysAsync(Ct)).Should().ContainSingle().Subject;
        (record.Name, record.Scope, record.ExpiresAt, record.KeyHash).Should().Be(("browser-script", ApiKeyScope.Operate, (DateTimeOffset?)null, ApiKeySecrets.Hash(key)));
        using (var client = new HttpClient { BaseAddress = host.Address })
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, host.DashboardUrl + "api/access");
            request.Headers.TryAddWithoutValidation(ApiKeyText.HeaderName, key);
            using var response = await client.SendAsync(request, Ct);
            response.StatusCode.Should().Be(HttpStatusCode.OK);
            (await response.Content.ReadAsStringAsync(Ct)).Should().Contain("\"principal\":\"apikey:browser-script\"");
        }

        await page.ReloadAsync();

        var row = page.Locator("tr[data-api-key='browser-script']");
        await Expect(row).ToHaveAttributeAsync("data-api-key-state", "active", DashboardPages.Attribute);
        await Expect(page.GetByTestId("new-key-value")).ToHaveCountAsync(0);
        (await page.ContentAsync()).Should().NotContain(key, "the key is never shown again");
        (await page.Locator("body").InnerTextAsync()).Should().NotContain(key);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Req", "REQ-337")]
    [Trait("Req", "INV-307")]
    public async Task ThePageOffersCreateAndRevoke_ByWhetherAKeyAuthenticatedTheSession_NotByThePrincipalsName(bool byApiKey)
    {
        await using var host = await BrowserHost.StartAsync(dashboard: d => d.RequireApiKey());
        await using var context = await browser.NewContextAsync();

        // The open Development host authenticates no one, so the session's access is answered as a user's whose name
        // looks like a key's, or as a key's; the server's answers to both are proven over HTTP.
        await context.RouteAsync("**/api/access", route => route.FulfillAsync(new RouteFulfillOptions
        {
            Status = 200,
            ContentType = "application/json",
            Body = "{\"principal\":\"apikey:ci\",\"authenticated\":true,\"permission\":\"operate\",\"readOnly\":false,\"apiKeys\":true," +
                $"\"byApiKey\":{(byApiKey ? "true" : "false")}}}",
        }));
        var page = await context.NewPageAsync();
        await page.GotoAsync(new Uri(host.DashboardUrl, "#/api-keys").ToString());
        await Expect(page.GetByTestId("api-keys-empty")).ToBeVisibleAsync(DashboardPages.Visible);

        if (byApiKey)
        {
            await Expect(page.GetByTestId("operate-note")).ToContainTextAsync("authenticated by an API key", new LocatorAssertionsToContainTextOptions { Timeout = DashboardPages.Timeout });
            await Expect(page.GetByTestId("create-key")).ToHaveCountAsync(0);
        }
        else
        {
            await Expect(page.GetByTestId("create-key")).ToBeVisibleAsync(DashboardPages.Visible);
            await Expect(page.GetByTestId("operate-note")).ToHaveCountAsync(0);
        }
    }

    [Fact]
    [Trait("Req", "REQ-337")]
    [Trait("Req", "REQ-339")]
    public async Task TheList_IsReadOnEntryAndAfterACreate_NotOnEveryChangeTheOverviewShows_AsReadingItMarksExpiredKeys()
    {
        await using var host = await BrowserHost.StartAsync(dashboard: d => d.RequireApiKey());
        await using var context = await browser.NewContextAsync();

        // Polling, so every overview the page takes is a response the test sees.
        await context.RouteAsync("**/api/events", route => route.AbortAsync());
        var page = await context.NewPageAsync();
        var listReads = 0;
        var overviews = 0;
        page.Request += (_, request) =>
        {
            if (request.Method == "GET" && new Uri(request.Url).AbsolutePath.EndsWith("/api/keys", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref listReads);
            }
        };
        page.Response += (_, response) =>
        {
            if (DashboardPages.IsOverview(response.Url) && response.Status == 200)
            {
                Interlocked.Increment(ref overviews);
            }
        };
        await page.GotoAsync(new Uri(host.DashboardUrl, "#/api-keys").ToString());
        await Expect(page.GetByTestId("api-keys-empty")).ToBeVisibleAsync(DashboardPages.Visible);
        Volatile.Read(ref listReads).Should().Be(1, "the page reads the list on entry");

        // The second overview after the change was read after it, so the page has the changed counts; by the third,
        // 2 s later, a read the change caused would have been sent.
        var before = Volatile.Read(ref overviews);
        await host.InStateAsync(JobState.Enqueued);
        await Eventually.Async(() => Volatile.Read(ref overviews) >= before + 3, "the page has polled the changed overview, and once more");
        Volatile.Read(ref listReads).Should().Be(1, "a change of the overview does not read the list again");

        await page.GetByLabel("Name").FillAsync("after-entry");
        await page.GetByTestId("create-key").GetByRole(AriaRole.Button, new LocatorGetByRoleOptions { Name = "Create" }).ClickAsync();
        ApiKeySecrets.Add((await page.GetByTestId("new-key-value").TextContentAsync())!);
        await Expect(page.Locator("tr[data-api-key='after-entry']")).ToHaveAttributeAsync("data-api-key-state", "active", DashboardPages.Attribute);
        Volatile.Read(ref listReads).Should().Be(2, "a create reads the list again");
    }
}
