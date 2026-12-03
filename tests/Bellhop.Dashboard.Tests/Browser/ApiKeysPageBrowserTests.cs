using System.Net;
using Bellhop.Storage;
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
        var record = (await host.Store.GetApiKeysAsync(Ct)).Should().ContainSingle().Subject;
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
}
