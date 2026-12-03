using System.Text.Json;
using Bellhop.Jobs;
using Bellhop.Storage;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Bellhop.Dashboard.Tests.Browser;

/// <summary>
/// The tags page in a browser: each tag's counts, its link to the jobs list filtered by it, and a bulk action by tag
/// that asks to confirm, shows its counts and goes on with the rest where the server's bound stopped it.
/// </summary>
public sealed class TagsPageBrowserTests(BrowserFixture browser)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "REQ-325")]
    [Trait("Req", "REQ-308")]
    public async Task ATagsRow_ShowsItsCounts_AndItsLinkOpensTheJobsListOfExactlyItsJobs()
    {
        await using var host = await BrowserHost.StartAsync();
        var t1 = new List<string>();
        foreach (var state in new[] { JobState.Enqueued, JobState.Succeeded, JobState.DeadLettered, JobState.Failed })
        {
            t1.Add((await TaggedJobs.InStateAsync(host.Store, state, ["t1"])).Value);
        }

        await TaggedJobs.InStateAsync(host.Store, JobState.Enqueued, ["t2"]);
        await host.InStateAsync(JobState.Enqueued);
        await using var context = await browser.NewContextAsync();
        var page = await context.NewPageAsync();

        await page.GotoAsync(host.DashboardUrl + "#/tags");

        var row = page.Locator("tr[data-tag='t1']");
        await Expect(row.Locator("[data-jobs]")).ToHaveAttributeAsync("data-jobs", "4", DashboardPages.Attribute);
        await Expect(row.Locator("[data-succeeded]")).ToHaveAttributeAsync("data-succeeded", "1");
        await Expect(row.Locator("[data-failed]")).ToHaveAttributeAsync("data-failed", "1");
        await Expect(page.Locator("tr[data-tag='t2'] [data-jobs]")).ToHaveAttributeAsync("data-jobs", "1");

        await row.GetByTestId("tag-jobs-link").ClickAsync();

        var rows = page.Locator("tr[data-job-id]");
        await Expect(rows).ToHaveCountAsync(t1.Count, new LocatorAssertionsToHaveCountOptions { Timeout = DashboardPages.Timeout });
        (await rows.EvaluateAllAsync<string[]>("rows => rows.map(r => r.dataset.jobId)")).Should().BeEquivalentTo(t1, "the jobs list shows exactly t1's jobs");
        new Uri(page.Url).Fragment.Should().Be("#/jobs?tag=t1");
    }

    [Fact]
    [Trait("Req", "REQ-326")]
    [Trait("Req", "REQ-134")]
    public async Task ABulkCancelByTag_AsksToConfirm_CancelsTheJobsNotFinished_AndShowsTheCounts()
    {
        await using var host = await BrowserHost.StartAsync();
        var waiting = new[]
        {
            await TaggedJobs.InStateAsync(host.Store, JobState.Enqueued, ["t"]),
            await TaggedJobs.InStateAsync(host.Store, JobState.Scheduled, ["t"]),
        };
        var done = await TaggedJobs.InStateAsync(host.Store, JobState.Succeeded, ["t"]);
        await using var context = await browser.NewContextAsync();
        var page = await context.NewPageAsync();
        await page.GotoAsync(host.DashboardUrl + "#/tags");
        var row = page.Locator("tr[data-tag='t']");

        await row.GetByRole(AriaRole.Button, new LocatorGetByRoleOptions { Name = "Cancel jobs the jobs tagged t" }).ClickAsync();
        await Expect(row.GetByTestId("confirm")).ToContainTextAsync("Cancel every job tagged t that has not finished?");
        host.Store.ListJobs().Should().NotContain(j => j.State == JobState.Cancelled, "nothing changes before it is confirmed");
        await row.GetByRole(AriaRole.Button, new LocatorGetByRoleOptions { Name = "Confirm cancel of the jobs tagged t" }).ClickAsync();

        var result = row.GetByTestId("action-result").Locator("[data-changed]");
        await Expect(result).ToHaveAttributeAsync("data-changed", "2", DashboardPages.Attribute);
        await Expect(result).ToHaveAttributeAsync("data-skipped", "1");
        await Expect(result).ToHaveAttributeAsync("data-more", "false");
        await Expect(result).ToHaveTextAsync("Cancelled 2 jobs. Skipped 1 job that had finished or had already been asked to stop, or were gone.");
        foreach (var id in waiting)
        {
            (await host.Store.GetJobAsync(id, Ct))!.State.Should().Be(JobState.Cancelled);
        }

        (await host.Store.GetJobAsync(done, Ct))!.State.Should().Be(JobState.Succeeded);
        await Expect(row.GetByTestId("tag-rest")).ToHaveCountAsync(0);
    }

    [Fact]
    [Trait("Req", "REQ-326")]
    public async Task ABulkCancelThatStopsAtTheServersBound_OffersToCancelTheRest_WhichGoesOnAfterWhereItStopped()
    {
        await using var host = await BrowserHost.StartAsync();
        for (var i = 0; i <= JobIndexPage.MaxSize; i++)
        {
            await host.Store.CreateJobAsync(new NewJob("PlainJob", "{}", "bulk", tags: ["many"]), "client", Ct);
        }

        await using var context = await browser.NewContextAsync();
        var page = await context.NewPageAsync();
        var bodies = new List<JsonElement>();
        page.Request += (_, request) =>
        {
            if (request.Url.EndsWith("/api/tags/cancel", StringComparison.Ordinal))
            {
                using var body = JsonDocument.Parse(request.PostData!);
                lock (bodies)
                {
                    bodies.Add(body.RootElement.Clone());
                }
            }
        };
        await page.GotoAsync(host.DashboardUrl + "#/tags");
        var row = page.Locator("tr[data-tag='many']");
        await row.GetByRole(AriaRole.Button, new LocatorGetByRoleOptions { Name = "Cancel jobs the jobs tagged many" }).ClickAsync();
        await row.GetByRole(AriaRole.Button, new LocatorGetByRoleOptions { Name = "Confirm cancel of the jobs tagged many" }).ClickAsync();

        var result = row.GetByTestId("action-result").Locator("[data-changed]");
        await Expect(result).ToHaveAttributeAsync("data-changed", "1000", DashboardPages.Attribute);
        await Expect(result).ToHaveAttributeAsync("data-more", "true");
        host.Store.ListJobs().Count(j => j.State == JobState.Enqueued).Should().Be(1);

        await row.GetByTestId("tag-rest").ClickAsync();

        await Expect(result).ToHaveAttributeAsync("data-changed", "1", DashboardPages.Attribute);
        await Expect(result).ToHaveAttributeAsync("data-more", "false");
        await Expect(row.GetByTestId("tag-rest")).ToHaveCountAsync(0);
        host.Store.ListJobs().Should().OnlyContain(j => j.State == JobState.Cancelled);
        lock (bodies)
        {
            bodies.Should().HaveCount(2);
            bodies[0].TryGetProperty("after", out _).Should().BeFalse("the first run starts at the tag's first job");
            bodies[1].GetProperty("tag").GetString().Should().Be("many", "the rest is of the tag confirmed");
            bodies[1].GetProperty("after").GetString().Should().NotBeNullOrEmpty("it goes on after where the first run stopped");
        }
    }
}
