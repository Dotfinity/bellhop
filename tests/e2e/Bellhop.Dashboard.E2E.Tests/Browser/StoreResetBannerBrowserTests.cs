using System.Globalization;
using Bellhop.Jobs;
using Bellhop.Storage;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Bellhop.Dashboard.Tests.Browser;

/// <summary>
/// The overview page's warning of a store reset nobody acknowledged, over a store that records resets: its time and
/// what may have been lost, and, for an operator, the acknowledgement behind a confirm prompt, after which it goes.
/// </summary>
public sealed class StoreResetBannerBrowserTests(BrowserFixture browser)
{
    private const string _firstText = "2026-11-10T08:30:00.123456Z";
    private const string _laterText = "2026-11-10T08:45:00.654321Z";

    private static readonly DateTimeOffset _first = DateTimeOffset.Parse(_firstText, CultureInfo.InvariantCulture);
    private static readonly DateTimeOffset _later = DateTimeOffset.Parse(_laterText, CultureInfo.InvariantCulture);

    private static readonly LocatorAssertionsToBeHiddenOptions _hidden = new() { Timeout = DashboardPages.Timeout };

    [Fact]
    [Trait("Req", "REQ-525")]
    [Trait("Req", "INV-301")]
    public async Task AnUnacknowledgedReset_IsWarnedOf_AndAnOperatorAcknowledgesItAfterConfirming_SoTheBannerGoes()
    {
        await using var host = await StartAsync();
        var resets = ResetRecordingStore.Of(host.Services);
        resets.Record(_first);
        await using var context = await browser.NewContextAsync();
        var page = await context.NewPageAsync();

        await page.GotoAsync(host.DashboardUrl.ToString());

        var banner = page.GetByTestId("store-reset-banner");
        await Expect(banner).ToBeVisibleAsync(DashboardPages.Visible);
        (await banner.GetAttributeAsync("role")).Should().Be("alert", "assistive technology announces it");
        await Expect(banner).ToContainTextAsync("The store was reset at 2026-11-10 08:30:00 UTC, and nobody has acknowledged it.");
        var detail = page.GetByTestId("store-reset-detail");
        (await detail.GetAttributeAsync("data-reset-at")).Should().Be("2026-11-10T08:30:00.123456+00:00", "the page keeps the reset's time as read");
        await Expect(detail).ToContainTextAsync("Runtime-defined recurring jobs, the maintenance pause, queue pauses, runtime throttle limits and recurring-job pauses");

        // Cancelled first: nothing changes before it is confirmed.
        await Button(page, "Acknowledge the store reset at 2026-11-10 08:30:00 UTC").ClickAsync();
        await Expect(page.GetByTestId("confirm")).ToContainTextAsync("Acknowledge the store reset at 2026-11-10 08:30:00 UTC?");
        await Button(page, "Cancel acknowledgement of the store reset at 2026-11-10 08:30:00 UTC").ClickAsync();
        await Expect(page.GetByTestId("confirm")).ToBeHiddenAsync(_hidden);
        resets.Reset.Should().Be(new StoreReset(_first, false, null), "nothing changes before it is confirmed");
        resets.AcknowledgeCalls.Should().Be(0);

        await Button(page, "Acknowledge the store reset at 2026-11-10 08:30:00 UTC").ClickAsync();
        await Button(page, "Confirm acknowledgement of the store reset at 2026-11-10 08:30:00 UTC").ClickAsync();

        await Expect(banner).ToBeHiddenAsync(_hidden);
        await Expect(page.GetByTestId("left-result"))
            .ToHaveTextAsync("Acknowledged. The store reset at 2026-11-10 08:30:00 UTC is no longer shown as unacknowledged.");
        resets.Reset.Should().BeEquivalentTo(new { ResetAt = _first, Acknowledged = true }, "the page named the reset it showed");
        resets.AcknowledgeCalls.Should().Be(1);
    }

    [Fact]
    [Trait("Req", "REQ-525")]
    [Trait("Req", "INV-301")]
    public async Task OnAReadOnlyDashboard_TheBannerShows_WithNoAcknowledgeButton()
    {
        await using var host = await StartAsync(readOnly: true);
        ResetRecordingStore.Of(host.Services).Record(_first);
        await using var context = await browser.NewContextAsync();
        var page = await context.NewPageAsync();

        // The queues page says once the access is read, so the overview is reached with it known.
        await page.GotoAsync(host.DashboardUrl + "#/queues");
        await Expect(page.GetByTestId("operate-note")).ToHaveTextAsync("The dashboard is read-only, so it offers no actions.");
        await page.GetByRole(AriaRole.Link, new PageGetByRoleOptions { Name = "Overview", Exact = true }).ClickAsync();

        await Expect(page.GetByTestId("store-reset-banner")).ToBeVisibleAsync(DashboardPages.Visible);
        await Expect(page.GetByRole(AriaRole.Button, new PageGetByRoleOptions { Name = "Acknowledge" })).ToHaveCountAsync(0);
        ResetRecordingStore.Of(host.Services).AcknowledgeCalls.Should().Be(0);
    }

    public static TheoryData<bool> Recorded => [false, true];

    [Theory]
    [MemberData(nameof(Recorded))]
    [Trait("Req", "REQ-525")]
    public async Task WithNoResetOrAnAcknowledgedOne_NoBannerShows_UntilALaterResetIsRecorded(bool acknowledgedRecorded)
    {
        await using var host = await StartAsync();
        var resets = ResetRecordingStore.Of(host.Services);
        if (acknowledgedRecorded)
        {
            resets.Record(_first);
            (await resets.AcknowledgeResetAsync(_first, TestContext.Current.CancellationToken)).Outcome.Should().Be(StoreResetAcknowledgementOutcome.Acknowledged);
        }

        await using var context = await browser.NewContextAsync();
        var page = await context.NewPageAsync();

        await page.RunAndWaitForResponseAsync(() => page.GotoAsync(host.DashboardUrl.ToString()), "**/api/store/reset");
        await DashboardPages.LoadedAsync(page, "stream");

        await Expect(page.GetByTestId("store-reset-banner")).ToHaveCountAsync(0);

        // A later reset shows once the page reads again, as it does when the overview changes.
        resets.Record(_later);
        await host.InStateAsync(JobState.Enqueued);

        await Expect(page.GetByTestId("store-reset-banner")).ToContainTextAsync("The store was reset at 2026-11-10 08:45:00 UTC", new() { Timeout = DashboardPages.Timeout });
    }

    private static Task<BrowserHost> StartAsync(bool readOnly = false) => BrowserHost.StartAsync(
        dashboard: readOnly ? d => d.ReadOnly() : null,
        wrapStore: store => new ResetRecordingStore(store));

    private static ILocator Button(IPage page, string name) =>
        page.GetByRole(AriaRole.Button, new PageGetByRoleOptions { Name = name, Exact = true });
}
