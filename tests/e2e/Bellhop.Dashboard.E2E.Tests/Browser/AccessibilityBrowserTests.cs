using Deque.AxeCore.Commons;
using Deque.AxeCore.Playwright;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Bellhop.Dashboard.Tests.Browser;

/// <summary>
/// An axe scan of every page, a job's detail page included, at WCAG 2.2 level AA finds no violation, in the light and
/// the dark theme (the System default follows the emulated scheme), with the no-worker banner showing and without it.
/// </summary>
public sealed class AccessibilityBrowserTests(BrowserFixture browser)
{
    internal static readonly List<string> WcagTags = ["wcag2a", "wcag2aa", "wcag21a", "wcag21aa", "wcag22aa"];

    public static TheoryData<string, bool> Themes => new()
    {
        { "light", true },
        { "light", false },
        { "dark", true },
        { "dark", false },
    };

    [Theory]
    [MemberData(nameof(Themes))]
    [Trait("Req", "NFR-50")]
    public async Task AnAxeScanAtWcag22AA_FindsNoViolationOnAnyPage(string theme, bool banner)
    {
        await using var host = await BrowserHost.StartAsync();
        if (!banner)
        {
            await host.HeartbeatAsync();
        }

        await using var context = await browser.NewContextAsync(new BrowserNewContextOptions
        {
            ColorScheme = theme == "dark" ? ColorScheme.Dark : ColorScheme.Light,

            // The banner's border then stands still, so the contrast axe measures is the same on every run.
            ReducedMotion = ReducedMotion.Reduce,
        });

        foreach (var url in await DashboardPages.CheckedAsync(context, host, host.DashboardUrl))
        {
            var page = await context.NewPageAsync();
            await page.GotoAsync(url);
            await DashboardPages.LoadedAsync(page, "stream");
            await (banner ? Expect(DashboardPages.Banner(page)).ToBeVisibleAsync(DashboardPages.Visible) : Expect(DashboardPages.Banner(page)).ToBeHiddenAsync());
            (await page.EvaluateAsync<bool>("document.documentElement.classList.contains('dark')")).Should().Be(theme == "dark", "the System theme follows the browser's scheme");

            var result = await page.RunAxe(new AxeRunOptions { RunOnly = new RunOnlyOptions { Type = "tag", Values = WcagTags } });

            result.Violations.Should().BeEmpty(
                "{0} in the {1} theme{2}: {3}",
                url,
                theme,
                banner ? " with the banner" : "",
                string.Join("; ", result.Violations.Select(v => $"{v.Id} ({v.Impact}): {v.Help} at {string.Join(", ", v.Nodes.Select(n => n.Html))}")));
            result.Passes.Should().NotBeEmpty("the scan checked the page");
            await page.CloseAsync();
        }
    }

    [Theory]
    [InlineData("light")]
    [InlineData("dark")]
    [Trait("Req", "NFR-50")]
    [Trait("Req", "REQ-318")]
    public async Task AJobPageWithALink_FindsNoViolation(string theme)
    {
        await using var host = await JobPageBrowserTests.StartLinkedAsync();
        var id = await JobPageBrowserTests.LinkedJobAsync(host, "ana@example.com");
        await using var context = await browser.NewContextAsync(new BrowserNewContextOptions
        {
            ColorScheme = theme == "dark" ? ColorScheme.Dark : ColorScheme.Light,
            ReducedMotion = ReducedMotion.Reduce,
        });
        var page = await context.NewPageAsync();
        await page.GotoAsync(host.DashboardUrl + "#/jobs/" + id.Value);
        await Expect(page.GetByTestId("job-link")).ToBeVisibleAsync(DashboardPages.Visible);

        var result = await page.RunAxe(new AxeRunOptions { RunOnly = new RunOnlyOptions { Type = "tag", Values = WcagTags } });

        result.Violations.Should().BeEmpty(
            "{0}: {1}", theme, string.Join("; ", result.Violations.Select(v => $"{v.Id} ({v.Impact}): {v.Help} at {string.Join(", ", v.Nodes.Select(n => n.Html))}")));
    }

    [Theory]
    [InlineData("light")]
    [InlineData("dark")]
    [Trait("Req", "NFR-50")]
    [Trait("Req", "REQ-525")]
    public async Task TheStoreResetBanner_WithItsConfirmPromptOpen_FindsNoViolation(string theme)
    {
        await using var host = await BrowserHost.StartAsync(wrapStore: store => new ResetRecordingStore(store));
        ResetRecordingStore.Of(host.Services).Record(new DateTimeOffset(2026, 11, 10, 8, 30, 0, TimeSpan.Zero));
        await using var context = await browser.NewContextAsync(new BrowserNewContextOptions
        {
            ColorScheme = theme == "dark" ? ColorScheme.Dark : ColorScheme.Light,
            ReducedMotion = ReducedMotion.Reduce,
        });
        var page = await context.NewPageAsync();
        await page.GotoAsync(host.DashboardUrl.ToString());
        await Expect(page.GetByTestId("store-reset-banner")).ToBeVisibleAsync(DashboardPages.Visible);
        await page.GetByRole(AriaRole.Button, new PageGetByRoleOptions { Name = "Acknowledge the store reset at 2026-11-10 08:30:00 UTC" }).ClickAsync();
        await Expect(page.GetByTestId("confirm")).ToBeVisibleAsync(DashboardPages.Visible);

        var result = await page.RunAxe(new AxeRunOptions { RunOnly = new RunOnlyOptions { Type = "tag", Values = WcagTags } });

        result.Violations.Should().BeEmpty(
            "{0}: {1}", theme, string.Join("; ", result.Violations.Select(v => $"{v.Id} ({v.Impact}): {v.Help} at {string.Join(", ", v.Nodes.Select(n => n.Html))}")));
        result.Passes.Should().NotBeEmpty("the scan checked the page");
    }

    [Fact]
    [Trait("Req", "NFR-50")]
    public async Task TheScan_ReportsAViolationOnThePage_SoTheCheckAboveCanFail()
    {
        await using var host = await BrowserHost.StartAsync();
        await using var context = await browser.NewContextAsync();
        var page = await context.NewPageAsync();
        await page.GotoAsync(host.DashboardUrl.ToString());
        await DashboardPages.LoadedAsync(page, "stream");
        await page.EvaluateAsync("document.querySelector('main').append(Object.assign(document.createElement('img'), { src: 'favicon.svg' }))");

        var result = await page.RunAxe(new AxeRunOptions { RunOnly = new RunOnlyOptions { Type = "tag", Values = WcagTags } });

        result.Violations.Select(v => v.Id).Should().Contain("image-alt");
    }
}
