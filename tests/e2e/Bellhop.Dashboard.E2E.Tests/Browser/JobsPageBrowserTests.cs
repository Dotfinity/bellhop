using System.Web;
using Bellhop.Jobs;
using Bellhop.Storage;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Bellhop.Dashboard.Tests.Browser;

/// <summary>
/// The jobs list in a browser: it shows the stored jobs newest first with each state's count on its chip, the filter
/// form narrows it, each row links to the job's detail page, and a new job appears without a reload.
/// </summary>
public sealed class JobsPageBrowserTests(BrowserFixture browser)
{
    [Fact]
    [Trait("Req", "REQ-308")]
    public async Task TheList_ShowsTheStoredJobsNewestFirst_AndEachStatesCountOnItsChip()
    {
        await using var host = await BrowserHost.StartAsync();
        await SeedEveryStateAsync(host);
        await using var context = await browser.NewContextAsync();
        var page = await context.NewPageAsync();

        await page.GotoAsync(JobsUrl(host));

        var ids = Newest(host.Store.ListJobs());
        await Expect(Rows(page)).ToHaveCountAsync(ids.Count, new LocatorAssertionsToHaveCountOptions { Timeout = DashboardPages.Timeout });
        (await RowIdsAsync(page)).Should().Equal(ids, "every stored job, newest first");
        foreach (var state in Enum.GetValues<JobState>())
        {
            await DashboardPages.ShowsAsync(page, host.Store, state);
        }

        var first = page.Locator($"tr[data-job-id='{ids[0]}'] a");
        (await first.GetAttributeAsync("href")).Should().Be($"#/jobs/{ids[0]}", "each row links to its job's page");
        (await page.Locator("[aria-label='Jobs by state'] a[aria-current=true]").InnerTextAsync()).Should().StartWith("All");
    }

    [Fact]
    [Trait("Req", "REQ-308")]
    public async Task FilteringByAStateThroughTheForm_ShowsExactlyThatStatesJobs_AndAFilterMatchingNothingShowsSo()
    {
        await using var host = await BrowserHost.StartAsync();
        await SeedEveryStateAsync(host);
        await using var context = await browser.NewContextAsync();
        var page = await context.NewPageAsync();
        await page.GotoAsync(JobsUrl(host));
        await Expect(Rows(page).First).ToBeVisibleAsync(DashboardPages.Visible);

        await page.Locator("#filter-state").SelectOptionAsync("failed");
        await page.GetByRole(AriaRole.Button, new PageGetByRoleOptions { Name = "Apply filters" }).ClickAsync();

        await Expect(page).ToHaveURLAsync(JobsUrl(host) + "?state=failed", new PageAssertionsToHaveURLOptions { Timeout = DashboardPages.Timeout });
        var failed = Newest(host.Store.ListJobs().Where(j => j.State == JobState.Failed));
        await Expect(Rows(page)).ToHaveCountAsync(failed.Count, new LocatorAssertionsToHaveCountOptions { Timeout = DashboardPages.Timeout });
        (await RowIdsAsync(page)).Should().Equal(failed, "exactly the failed jobs");
        (await page.Locator("a[data-state=failed]").GetAttributeAsync("aria-current")).Should().Be("true", "the chip of the state shown is marked");

        await page.Locator("#filter-queue").FillAsync("nowhere");
        await page.GetByRole(AriaRole.Button, new PageGetByRoleOptions { Name = "Apply filters" }).ClickAsync();

        await Expect(page.GetByTestId("jobs-empty")).ToBeVisibleAsync(DashboardPages.Visible);
        await Expect(Rows(page)).ToHaveCountAsync(0);
        await Expect(page.GetByTestId("jobs-error")).ToHaveCountAsync(0);
    }

    public static TheoryData<string, string> IndexFilters => new()
    {
        { "tag", IJobIndex.TagIndex },
        { "correlationId", IJobIndex.CorrelationIdIndex },
    };

    [Theory]
    [MemberData(nameof(IndexFilters))]
    [Trait("Req", "REQ-308")]
    [Trait("Req", "TECH-32")]
    public async Task AnIndexValueTypedWithSpaces_IsSentAsTyped_WhileANameIsTrimmed(string filter, string index)
    {
        await using var host = await BrowserHost.StartAsync();
        var spaced = await host.InStateAsync(JobState.Enqueued);
        var bare = await host.InStateAsync(JobState.Enqueued);
        var ct = TestContext.Current.CancellationToken;
        await host.Store.AddAsync(spaced, index, " vip ", ct);
        await host.Store.AddAsync(bare, index, "vip", ct);
        await using var context = await browser.NewContextAsync();
        var page = await context.NewPageAsync();
        var requested = new List<string>();
        page.Request += (_, request) =>
        {
            if (request.Url.Contains("/api/jobs?", StringComparison.Ordinal))
            {
                lock (requested)
                {
                    requested.Add(request.Url);
                }
            }
        };
        await page.GotoAsync(JobsUrl(host));
        await Expect(Rows(page)).ToHaveCountAsync(2, new LocatorAssertionsToHaveCountOptions { Timeout = DashboardPages.Timeout });

        await page.Locator("#filter-name").FillAsync("  PlainJob ");
        await page.Locator("#filter-" + filter).FillAsync(" vip ");
        await page.GetByRole(AriaRole.Button, new PageGetByRoleOptions { Name = "Apply filters" }).ClickAsync();

        await Expect(Rows(page)).ToHaveCountAsync(1, new LocatorAssertionsToHaveCountOptions { Timeout = DashboardPages.Timeout });
        await Expect(Rows(page).First).ToHaveAttributeAsync("data-job-id", spaced.Value, DashboardPages.Attribute);
        string sent;
        lock (requested)
        {
            sent = requested.Last(u => u.Contains(filter + "=", StringComparison.Ordinal));
        }

        var query = HttpUtility.ParseQueryString(new Uri(sent).Query);
        query[filter].Should().Be(" vip ", "an index value is filed exactly as it was set, blanks included");
        query["name"].Should().Be("PlainJob", "a name has no blanks at its ends, so they are trimmed");
        await Expect(page.GetByTestId("jobs-error")).ToHaveCountAsync(0);
    }

    [Fact]
    [Trait("Req", "REQ-308")]
    [Trait("Req", "REQ-309")]
    public async Task ARowsLink_LandsOnThatJobsDetailPage()
    {
        await using var host = await BrowserHost.StartAsync();
        var family = await host.FamilyAsync();
        await using var context = await browser.NewContextAsync();
        var page = await context.NewPageAsync();
        await page.GotoAsync(JobsUrl(host));

        await page.Locator($"tr[data-job-id='{family.Job.Value}'] a").ClickAsync();

        await Expect(DashboardPages.Detail(page)).ToHaveAttributeAsync("data-job-id", family.Job.Value, DashboardPages.Attribute);
        page.Url.Should().EndWith("#/jobs/" + family.Job.Value);
    }

    public static TheoryData<string> Transports => ["stream", "polling"];

    [Theory]
    [MemberData(nameof(Transports))]
    [Trait("Req", "REQ-308")]
    [Trait("Req", "REQ-315")]
    public async Task ANewJob_AppearsAtTheTopWithoutAReload(string transport)
    {
        await using var host = await BrowserHost.StartAsync();
        await host.InStateAsync(JobState.Succeeded);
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
        await page.GotoAsync(JobsUrl(host));
        await DashboardPages.LoadedAsync(page, transport);
        await Expect(Rows(page)).ToHaveCountAsync(1, new LocatorAssertionsToHaveCountOptions { Timeout = DashboardPages.Timeout });

        var added = await host.InStateAsync(JobState.Enqueued);

        await Expect(Rows(page).First).ToHaveAttributeAsync("data-job-id", added.Value, DashboardPages.Attribute);
        await Expect(Rows(page)).ToHaveCountAsync(2);
        navigations.Should().Be(1, "the page was not reloaded");
    }

    [Fact]
    [Trait("Req", "REQ-316")]
    [Trait("Req", "REQ-308")]
    public async Task AJobWithProgress_ShowsABarAtItsFractionWithThePercentage_AndAJobWithoutShowsNone()
    {
        await using var host = await BrowserHost.StartAsync();
        var ct = TestContext.Current.CancellationToken;
        var third = await ProcessingAsync(host, 1.0 / 3);
        (await host.Store.EndRunAsync(third.Job.Id, third.LeaseToken, "node-a", RunOutcome.Succeeded(), ct)).Should().NotBeNull();
        var zero = await ProcessingAsync(host, 0);
        var none = await host.InStateAsync(JobState.Enqueued);
        var ranWithout = await host.InStateAsync(JobState.Succeeded);
        await using var context = await browser.NewContextAsync();
        var page = await context.NewPageAsync();

        await page.GotoAsync(JobsUrl(host));

        await Expect(Rows(page)).ToHaveCountAsync(4, new LocatorAssertionsToHaveCountOptions { Timeout = DashboardPages.Timeout });
        await ShowsBarAsync(page, third.Job.Id, 1.0 / 3, "33%");
        await ShowsBarAsync(page, zero.Job.Id, 0, "0%");
        foreach (var id in new[] { none, ranWithout })
        {
            await Expect(ProgressCell(page, id)).ToHaveTextAsync("None");
            await Expect(Bar(page, id)).ToHaveCountAsync(0);
        }

        await Expect(page.GetByRole(AriaRole.Columnheader, new PageGetByRoleOptions { Name = "Progress", Exact = true })).ToBeVisibleAsync();
    }

    [Fact]
    [Trait("Req", "REQ-316")]
    [Trait("Req", "REQ-308")]
    [Trait("Req", "REQ-315")]
    public async Task WhileTheListShowsAProcessingJob_ItsBarMovesWithEachReport_WithoutAReload()
    {
        await using var host = await BrowserHost.StartAsync();
        var ct = TestContext.Current.CancellationToken;
        var run = await ProcessingAsync(host, 0.2);
        await using var context = await browser.NewContextAsync();
        var page = await context.NewPageAsync();
        var navigations = 0;
        page.FrameNavigated += (_, frame) =>
        {
            if (frame == page.MainFrame)
            {
                Interlocked.Increment(ref navigations);
            }
        };
        await page.GotoAsync(JobsUrl(host));
        await DashboardPages.LoadedAsync(page, "stream");
        await ShowsBarAsync(page, run.Job.Id, 0.2, "20%");
        var overview = await host.OverviewAsync();

        // A report changes no state, so the overview the list otherwise refreshes on stays the same.
        (await host.Store.SetJobProgressAsync(run.Job.Id, run.LeaseToken, 0.65, "most of it", ct)).Should().BeTrue();

        await ShowsBarAsync(page, run.Job.Id, 0.65, "65%");
        (await host.OverviewAsync()).GetProperty("counts").GetRawText().Should().Be(
            overview.GetProperty("counts").GetRawText(), "the bar moved on its own re-read, not on a change of the counts");

        (await host.Store.SetJobProgressAsync(run.Job.Id, run.LeaseToken, 1, "done", ct)).Should().BeTrue();
        (await host.Store.EndRunAsync(run.Job.Id, run.LeaseToken, "node-a", RunOutcome.Succeeded(), ct)).Should().NotBeNull();

        await Expect(Rows(page).First).ToContainTextAsync("Succeeded", new LocatorAssertionsToContainTextOptions { Timeout = DashboardPages.Timeout });
        await ShowsBarAsync(page, run.Job.Id, 1, "100%");
        navigations.Should().Be(1, "the page was not reloaded");
    }

    private static string JobsUrl(BrowserHost host) => host.DashboardUrl + "#/jobs";

    private static ILocator ProgressCell(IPage page, JobId id) =>
        page.GetByTestId("jobs-table").Locator($"tr[data-job-id='{id.Value}'] [data-testid=jobs-progress]");

    private static ILocator Bar(IPage page, JobId id) => ProgressCell(page, id).GetByTestId("jobs-progress-bar");

    /// <summary>Waits until the row of <paramref name="id"/> shows its bar at <paramref name="fraction"/> with <paramref name="percent"/> beside it.</summary>
    private static async Task ShowsBarAsync(IPage page, JobId id, double fraction, string percent)
    {
        await Expect(Bar(page, id)).ToHaveJSPropertyAsync("value", fraction, new LocatorAssertionsToHaveJSPropertyOptions { Timeout = DashboardPages.Timeout });
        await Expect(Bar(page, id)).ToHaveJSPropertyAsync("max", 1);
        await Expect(Bar(page, id)).ToHaveAccessibleNameAsync($"Progress of job {id.Value}");
        await Expect(ProgressCell(page, id)).ToHaveTextAsync(percent);
    }

    /// <summary>A job claimed through the store, under a lease no test outlasts, whose run reported <paramref name="fraction"/>.</summary>
    private static async Task<ClaimedJob> ProcessingAsync(BrowserHost host, double fraction)
    {
        var ct = TestContext.Current.CancellationToken;
        var id = (await host.Store.CreateJobAsync(new NewJob("PlainJob", "{}", $"q-{Guid.NewGuid():N}"), "client", ct)).JobId;
        var run = (await host.Store.ClaimJobByIdAsync(id, "node-a", TimeSpan.FromHours(1), ct)).Claimed!;
        (await host.Store.SetJobProgressAsync(id, run.LeaseToken, fraction, "reported", ct)).Should().BeTrue();
        return run;
    }

    private static ILocator Rows(IPage page) => page.GetByTestId("jobs-table").Locator("tr[data-job-id]");

    private static async Task<List<string>> RowIdsAsync(IPage page) =>
        [.. await Rows(page).EvaluateAllAsync<string[]>("rows => rows.map(r => r.dataset.jobId)")];

    private static List<string> Newest(IEnumerable<JobInfo> jobs) => [.. jobs.Select(j => j.Id.Value).OrderDescending(StringComparer.Ordinal)];

    /// <summary>One or two jobs in each state, so the chips' counts differ.</summary>
    private static async Task SeedEveryStateAsync(BrowserHost host)
    {
        var states = Enum.GetValues<JobState>();
        for (var i = 0; i < states.Length; i++)
        {
            for (var n = 0; n <= i % 2; n++)
            {
                await host.InStateAsync(states[i]);
            }
        }

        host.Store.ListJobs().Should().HaveCount(states.Length + (states.Length / 2));
    }
}
