using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Bellhop.Dashboard.Tests.Browser;

/// <summary>
/// Magic UI's animations respect prefers-reduced-motion: with reduced motion emulated, nothing on any page animates,
/// though the no-worker banner, whose Shine Border animates otherwise, is showing.
/// </summary>
public sealed class ReducedMotionBrowserTests(BrowserFixture browser)
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait("Req", "TECH-93")]
    [Trait("Req", "NFR-50")]
    public async Task WithReducedMotion_NoAnimationRuns_AndWithout_TheBannersShineBorderDoes(bool reduce)
    {
        await using var host = await BrowserHost.StartAsync();
        await using var context = await browser.NewContextAsync(new BrowserNewContextOptions
        {
            ReducedMotion = reduce ? ReducedMotion.Reduce : ReducedMotion.NoPreference,
        });

        foreach (var url in await DashboardPages.DiscoverAsync(context, host.DashboardUrl))
        {
            var page = await context.NewPageAsync();
            await page.GotoAsync(url);
            await DashboardPages.LoadedAsync(page, "stream");
            await Expect(DashboardPages.Banner(page)).ToBeVisibleAsync(DashboardPages.Visible);

            var animations = await page.EvaluateAsync<string[]>(
                "document.getAnimations().map(a => (a.animationName ?? a.constructor.name) + ' on ' + (a.effect?.target?.className ?? ''))");

            if (reduce)
            {
                animations.Should().BeEmpty("prefers-reduced-motion stops every animation");
            }
            else
            {
                animations.Should().Contain(a => a.StartsWith("shine", StringComparison.Ordinal), "the Shine Border animates, so the reduced case proves something");
            }

            await page.CloseAsync();
        }
    }
}
