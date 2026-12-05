using Bellhop.Jobs;
using Bellhop.Storage;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Bellhop.Dashboard.Tests.Browser;

/// <summary>
/// The queues page in a browser: each queue's depth, which changes without a reload as jobs are enqueued and claimed,
/// and the pause and resume actions made from the page.
/// </summary>
public sealed class QueuesPageBrowserTests(BrowserFixture browser)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static TheoryData<string> Transports => ["stream", "polling"];

    [Theory]
    [MemberData(nameof(Transports))]
    [Trait("Req", "REQ-312")]
    [Trait("Req", "REQ-315")]
    public async Task EachQueuesDepth_IsItsEnqueuedJobs_AndChangesWithoutAReload_AsJobsAreEnqueuedAndClaimed(string transport)
    {
        await using var host = await BrowserHost.StartAsync();
        await EnqueueAsync(host, "mail");
        await EnqueueAsync(host, "mail");
        await EnqueueAsync(host, "reports");
        await using var context = await browser.NewContextAsync();
        if (transport == "polling")
        {
            await context.AddInitScriptAsync("delete window.EventSource;");
        }

        var page = await context.NewPageAsync();
        var navigations = 0;
        page.FrameNavigated += (_, frame) =>
        {
            if (frame == page.MainFrame)
            {
                Interlocked.Increment(ref navigations);
            }
        };
        await page.GotoAsync(QueuesUrl(host));
        await DashboardPages.LoadedAsync(page, transport);
        await Expect(Depth(page, "mail")).ToHaveAttributeAsync("data-depth", "2", DashboardPages.Attribute);
        await Expect(Depth(page, "reports")).ToHaveAttributeAsync("data-depth", "1");

        await EnqueueAsync(host, "mail");

        await Expect(Depth(page, "mail")).ToHaveAttributeAsync("data-depth", "3", DashboardPages.Attribute);

        (await host.Store.ClaimJobAsync(new JobClaim("node-a", ["mail"], ["PlainJob"], TimeSpan.FromMinutes(1)), Ct)).Should().NotBeNull();

        await Expect(Depth(page, "mail")).ToHaveAttributeAsync("data-depth", "2", DashboardPages.Attribute);
        await Expect(Depth(page, "reports")).ToHaveAttributeAsync("data-depth", "1");
        navigations.Should().Be(1, "the page was not reloaded");
    }

    [Fact]
    [Trait("Req", "REQ-312")]
    [Trait("Req", "REQ-160")]
    [Trait("Req", "REQ-161")]
    public async Task Pause_AsksToConfirm_ThenMarksTheQueuePaused_AndResume_MarksItActiveAgain()
    {
        await using var host = await BrowserHost.StartAsync();
        await EnqueueAsync(host, "mail");
        await using var context = await browser.NewContextAsync();
        var page = await context.NewPageAsync();
        await page.GotoAsync(QueuesUrl(host));
        var row = Row(page, "mail");
        await Expect(row).ToHaveAttributeAsync("data-queue-state", "active", DashboardPages.Attribute);

        await row.GetByRole(AriaRole.Button, new LocatorGetByRoleOptions { Name = "Pause mail" }).ClickAsync();
        await Expect(row.GetByTestId("confirm")).ToContainTextAsync("Pause queue mail?");
        (await PausedAsync(host, "mail")).Should().BeFalse("nothing changes before it is confirmed");
        await row.GetByRole(AriaRole.Button, new LocatorGetByRoleOptions { Name = "Confirm pause of queue mail" }).ClickAsync();

        await Expect(row).ToHaveAttributeAsync("data-queue-state", "paused", DashboardPages.Attribute);
        await Expect(row.GetByTestId("action-result")).ToHaveTextAsync("Paused.");
        (await PausedAsync(host, "mail")).Should().BeTrue();

        await row.GetByRole(AriaRole.Button, new LocatorGetByRoleOptions { Name = "Resume mail" }).ClickAsync();

        await Expect(row).ToHaveAttributeAsync("data-queue-state", "active", DashboardPages.Attribute);
        await Expect(row.GetByTestId("action-result")).ToHaveTextAsync("Resumed.");
        (await PausedAsync(host, "mail")).Should().BeFalse();
    }

    [Fact]
    [Trait("Req", "REQ-312")]
    [Trait("Req", "REQ-161")]
    public async Task APausedQueueWithNoJob_IsListed_AndResumingIt_ShowsTheResultAfterTheQueueLeavesThePage()
    {
        await using var host = await BrowserHost.StartAsync();
        (await host.Queues.PauseAsync("idle", Ct)).Should().BeTrue();
        await using var context = await browser.NewContextAsync();
        var page = await context.NewPageAsync();
        await page.GotoAsync(QueuesUrl(host));
        var row = Row(page, "idle");
        await Expect(row).ToHaveAttributeAsync("data-queue-state", "paused", DashboardPages.Attribute);
        await Expect(Depth(page, "idle")).ToHaveAttributeAsync("data-depth", "0");

        await row.GetByRole(AriaRole.Button, new LocatorGetByRoleOptions { Name = "Resume idle" }).ClickAsync();

        await Expect(page.GetByTestId("queues-empty")).ToBeVisibleAsync(DashboardPages.Visible);
        await Expect(page.GetByTestId("left-result")).ToHaveTextAsync("Resumed. Queue idle is no longer listed: it holds no enqueued job and has no setting.");
        (await PausedAsync(host, "idle")).Should().BeFalse();
    }

    [Fact]
    [Trait("Req", "REQ-312")]
    [Trait("Req", "INV-302")]
    public async Task OnAReadOnlyDashboard_ThePageShowsTheDepths_OffersNoAction_AndSaysWhy()
    {
        await using var host = await BrowserHost.StartAsync(dashboard: d => d.ReadOnly());
        await EnqueueAsync(host, "mail");
        await using var context = await browser.NewContextAsync();
        var page = await context.NewPageAsync();

        await page.GotoAsync(QueuesUrl(host));

        await Expect(Depth(page, "mail")).ToHaveAttributeAsync("data-depth", "1", DashboardPages.Attribute);
        await Expect(page.GetByTestId("operate-note")).ToHaveTextAsync("The dashboard is read-only, so it offers no actions.");
        await Expect(page.GetByTestId("queues-table").GetByRole(AriaRole.Button)).ToHaveCountAsync(0);
    }

    private static string QueuesUrl(BrowserHost host) => host.DashboardUrl + "#/queues";

    private static ILocator Row(IPage page, string queue) => page.Locator($"tr[data-queue='{queue}']");

    private static ILocator Depth(IPage page, string queue) => Row(page, queue).Locator("[data-depth]");

    private static Task EnqueueAsync(BrowserHost host, string queue) =>
        host.Store.CreateJobAsync(new NewJob("PlainJob", "{}", queue), "client", Ct);

    private static async Task<bool> PausedAsync(BrowserHost host, string queue) =>
        (await host.Queues.GetControlsAsync(Ct)).Queues.Any(q => q.Name == queue && q.IsPaused);
}
