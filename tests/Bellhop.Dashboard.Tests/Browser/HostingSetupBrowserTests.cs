using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Bellhop.Dashboard.Tests.Browser;

/// <summary>
/// The dashboard behind a reverse proxy, under UsePathBase, in an IIS virtual directory and behind Azure Front Door,
/// with nothing added to the host but the standard forwarded-headers middleware (or the path base itself): the redirect
/// to the page lands under the prefix, the shell's links, the jobs list's link to a job and the job's links to its
/// parent and children resolve under it and load, and live updates arrive, on the stream and, when the stream fails, by
/// polling.
/// </summary>
public sealed class HostingSetupBrowserTests(BrowserFixture browser)
{
    public static TheoryData<string> Setups => new(HostingSetup.Names);

    [Theory]
    [MemberData(nameof(Setups))]
    [Trait("Req", "NFR-47")]
    [Trait("Req", "TECH-91")]
    public async Task TheRedirectToThePage_AndEveryLinkOfTheShell_ResolveUnderThePrefix_AndLoad(string setup)
    {
        await using var hosting = await HostingSetup.StartAsync(setup);
        await using var context = await browser.NewContextAsync();
        var page = await context.NewPageAsync();

        var response = await page.GotoAsync(hosting.EntryWithoutSlash.ToString());

        page.Url.Should().Be(hosting.Entry.ToString(), "the redirect from the path without its slash lands on the page under the prefix");
        response!.Status.Should().Be(200);
        await DashboardPages.LoadedAsync(page, "stream");

        var family = await hosting.Host.FamilyAsync();
        var links = await DashboardPages.CheckedAsync(context, hosting.Host, hosting.Entry);
        foreach (var link in links)
        {
            link.Should().StartWith(hosting.Entry.ToString(), "a link of the shell or the jobs list stays under the prefix");
            var linked = await context.NewPageAsync();
            (await linked.GotoAsync(link))!.Status.Should().Be(200);
            await DashboardPages.LoadedAsync(linked, "stream");
            await Expect(linked.Locator("nav a").First).ToBeVisibleAsync();
            if (await DashboardPages.Detail(linked).CountAsync() > 0)
            {
                var related = await linked.Locator("[data-testid=job-parent] a, [data-testid=job-children] a").EvaluateAllAsync<string[]>("links => links.map(a => a.href)");
                related.Should().HaveCount(1 + family.Children.Count).And.OnlyContain(
                    href => href.StartsWith(hosting.Entry.ToString(), StringComparison.Ordinal), "the job's links stay under the prefix");
                await linked.Locator("[data-testid=job-parent] a").ClickAsync();
                await Expect(DashboardPages.Detail(linked)).ToHaveAttributeAsync("data-job-id", family.Parent.Value, DashboardPages.Attribute);
            }

            await linked.CloseAsync();
        }

        links.Should().Contain(link => link.EndsWith("#/jobs/" + family.Job.Value, StringComparison.Ordinal), "a job's detail page is among the pages checked");
    }

    [Theory]
    [MemberData(nameof(Setups))]
    [Trait("Req", "NFR-47")]
    [Trait("Req", "REQ-312")]
    public async Task AnActionMadeFromAPage_ReachesTheDashboardThroughTheSetup_AndThePageShowsItsResult(string setup)
    {
        await using var hosting = await HostingSetup.StartAsync(setup);
        await hosting.Host.Store.CreateJobAsync(new Bellhop.Storage.NewJob("PlainJob", "{}", "mail"), "client", TestContext.Current.CancellationToken);
        await using var context = await browser.NewContextAsync();
        var page = await context.NewPageAsync();
        var posts = new List<string>();
        page.Request += (_, request) =>
        {
            if (request.Method == "POST")
            {
                lock (posts)
                {
                    posts.Add(request.Url);
                }
            }
        };
        await page.GotoAsync(hosting.Entry + "#/queues");
        var row = page.Locator("tr[data-queue='mail']");
        await Expect(row).ToHaveAttributeAsync("data-queue-state", "active", DashboardPages.Attribute);

        await row.GetByRole(AriaRole.Button, new LocatorGetByRoleOptions { Name = "Pause mail" }).ClickAsync();
        await row.GetByRole(AriaRole.Button, new LocatorGetByRoleOptions { Name = "Confirm pause of queue mail" }).ClickAsync();

        await Expect(row.GetByTestId("action-result")).ToHaveTextAsync("Paused.", new LocatorAssertionsToHaveTextOptions { Timeout = DashboardPages.Timeout });
        await Expect(row).ToHaveAttributeAsync("data-queue-state", "paused", DashboardPages.Attribute);
        (await hosting.Host.Queues.GetControlsAsync(TestContext.Current.CancellationToken)).Queues.Should().ContainSingle(q => q.Name == "mail" && q.IsPaused);
        lock (posts)
        {
            posts.Should().Equal([hosting.Entry + "api/queues/pause"], "the action is sent under the prefix");
        }
    }

    [Theory]
    [MemberData(nameof(Setups))]
    [Trait("Req", "NFR-47")]
    [Trait("Req", "REQ-315")]
    [Trait("Req", "TECH-89")]
    public async Task LiveUpdates_ArriveOnTheStream_ThroughTheSetup(string setup)
    {
        await using var hosting = await HostingSetup.StartAsync(setup);
        await using var context = await browser.NewContextAsync();

        await LiveUpdates.ArriveOnTheStreamAsync(context, hosting.Host, hosting.Entry);
    }

    [Theory]
    [MemberData(nameof(Setups))]
    [Trait("Req", "NFR-47")]
    [Trait("Req", "REQ-315")]
    public async Task WhenTheStreamFails_LiveUpdatesArriveByPolling_ThroughTheSetup(string setup)
    {
        await using var hosting = await HostingSetup.StartAsync(setup);
        await using var context = await browser.NewContextAsync();
        await context.RouteAsync("**/api/events", route => route.AbortAsync());

        await LiveUpdates.ArriveByPollingAsync(context, hosting.Host, hosting.Entry);
    }
}
