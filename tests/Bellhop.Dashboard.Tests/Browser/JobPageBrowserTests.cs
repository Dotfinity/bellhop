using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Bellhop.Jobs;
using Bellhop.Storage;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Bellhop.Dashboard.Tests.Browser;

/// <summary>
/// A job's detail page in a browser: its payload, timeline, attempts (an interrupted one marked), parameters, trace id
/// and the logs and progress it has not got; links to its parent and children that land on their pages; an unknown
/// job; and a state change shown in the timeline without a reload.
/// </summary>
public sealed class JobPageBrowserTests(BrowserFixture browser)
{
    private const string NoLogs = "No log lines were captured for this job.";
    private const string NoProgress = "No progress was reported for this job.";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "REQ-309")]
    public async Task TheDetailPage_ShowsThePayloadTimelineAttemptsParametersAndTrace_WithTheInterruptedAttemptMarked()
    {
        await using var host = await BrowserHost.StartAsync();
        var family = await host.FamilyAsync();
        await using var context = await browser.NewContextAsync();
        var page = await context.NewPageAsync();
        var errors = Errors(page);

        await page.GotoAsync(JobUrl(host, family.Job));

        await Expect(DashboardPages.Detail(page)).ToHaveAttributeAsync("data-job-id", family.Job.Value, DashboardPages.Attribute);
        (await page.GetByTestId("job-state").GetAttributeAsync("data-state")).Should().Be("enqueued");
        JsonNode.DeepEquals(JsonNode.Parse(await page.GetByTestId("job-payload").InnerTextAsync()), JsonNode.Parse(BrowserHost.FamilyPayload))
            .Should().BeTrue("the payload shown is the job's");

        var history = (await host.Store.GetJobHistoryAsync(family.Job, Ct))!;
        var changes = page.GetByTestId("job-timeline").Locator("li");
        await Expect(changes).ToHaveCountAsync(history.Count);
        (await changes.EvaluateAllAsync<string[]>("items => items.map(i => i.dataset.to + ' ' + i.dataset.reason)")).Should().Equal(
            history.Select(t => $"{DashboardPages.Name(t.To)} {Camel(t.Reason.ToString())}"), "every state change, in order");
        (await changes.AllInnerTextsAsync()).Select(t => t.Contains("on node", StringComparison.Ordinal)).Should().AllBeEquivalentTo(true);
        (await changes.Nth(5).InnerTextAsync()).Should().Contain("sweeper", "the change names the node that made it");

        var attempts = page.GetByTestId("job-attempts").Locator("li[data-outcome]");
        (await attempts.EvaluateAllAsync<string[]>("items => items.map(i => i.dataset.attempt + ' ' + i.dataset.outcome)")).Should().Equal(
            "1 failed", "2 interrupted");
        var failed = attempts.Nth(0);
        var interrupted = attempts.Nth(1);
        (await failed.GetByTestId("attempt-failure").InnerTextAsync()).Should().Contain(BrowserHost.FamilyFailure.ExceptionType).And.Contain(BrowserHost.FamilyFailure.Message);
        await Expect(interrupted.GetByTestId("attempt-failure")).ToHaveCountAsync(0);
        (await interrupted.InnerTextAsync()).Should().Contain("Interrupted", "the attempt is marked as interrupted");
        (await interrupted.InnerTextAsync()).Should().NotContain("Failed");
        (await interrupted.EvaluateAsync<string>("li => getComputedStyle(li).borderLeftStyle")).Should().Be(
            "dashed", "an interrupted attempt is drawn apart from a failed one");
        (await failed.EvaluateAsync<string>("li => getComputedStyle(li).borderLeftStyle")).Should().NotBe("dashed");

        (await page.GetByTestId("job-parameters").Locator("[data-parameter-key=step]").InnerTextAsync()).Should().Contain("1");
        (await page.GetByTestId("job-trace-id").InnerTextAsync()).Should().Be(BrowserHost.FamilyTraceId);
        (await page.GetByTestId("job-logs").InnerTextAsync()).Should().Contain(NoLogs);
        (await page.GetByTestId("job-progress").InnerTextAsync()).Should().Contain(NoProgress);
        await Expect(page.GetByTestId("job-error")).ToHaveCountAsync(0);
        errors.Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "REQ-309")]
    public async Task TheDetailPage_LinksToItsParentAndEachChild_AndEachLinkLandsOnThatJobsPage()
    {
        await using var host = await BrowserHost.StartAsync();
        var family = await host.FamilyAsync();
        await using var context = await browser.NewContextAsync();
        var page = await context.NewPageAsync();
        await page.GotoAsync(JobUrl(host, family.Job));
        await Expect(DashboardPages.Detail(page)).ToHaveAttributeAsync("data-job-id", family.Job.Value, DashboardPages.Attribute);

        (await page.GetByTestId("job-children").Locator("a[data-job-id]").EvaluateAllAsync<string[]>("links => links.map(a => a.dataset.jobId)"))
            .Should().BeEquivalentTo(family.Children.Select(c => c.Value), "a link to each child");

        await page.GetByTestId("job-parent").Locator($"a[data-job-id='{family.Parent.Value}']").ClickAsync();
        await Expect(DashboardPages.Detail(page)).ToHaveAttributeAsync("data-job-id", family.Parent.Value, DashboardPages.Attribute);
        await page.GetByTestId("job-children").Locator($"a[data-job-id='{family.Job.Value}']").ClickAsync();
        await Expect(DashboardPages.Detail(page)).ToHaveAttributeAsync("data-job-id", family.Job.Value, DashboardPages.Attribute);

        foreach (var child in family.Children)
        {
            await page.GetByTestId("job-children").Locator($"a[data-job-id='{child.Value}']").ClickAsync();

            await Expect(DashboardPages.Detail(page)).ToHaveAttributeAsync("data-job-id", child.Value, DashboardPages.Attribute);
            page.Url.Should().EndWith("#/jobs/" + child.Value);
            await Expect(page.GetByTestId("job-parent").Locator($"a[data-job-id='{family.Job.Value}']")).ToBeVisibleAsync(DashboardPages.Visible);
            await page.GoBackAsync();
            await Expect(DashboardPages.Detail(page)).ToHaveAttributeAsync("data-job-id", family.Job.Value, DashboardPages.Attribute);
        }
    }

    [Fact]
    [Trait("Req", "REQ-309")]
    public async Task AJobWithoutParentChildrenParametersTraceLogsOrProgress_ShowsTheRestWithoutAnError()
    {
        await using var host = await BrowserHost.StartAsync();
        var id = await host.InStateAsync(JobState.Enqueued);
        await using var context = await browser.NewContextAsync();
        var page = await context.NewPageAsync();
        var errors = Errors(page);

        await page.GotoAsync(JobUrl(host, id));

        await Expect(DashboardPages.Detail(page)).ToHaveAttributeAsync("data-job-id", id.Value, DashboardPages.Attribute);
        (await page.GetByTestId("job-parent").InnerTextAsync()).Should().Contain("This job has no parent.");
        (await page.GetByTestId("job-children").InnerTextAsync()).Should().Contain("This job has no children.");
        (await page.GetByTestId("job-parameters").InnerTextAsync()).Should().Contain("This job has no parameters.");
        (await page.GetByTestId("job-attempts").InnerTextAsync()).Should().Contain("No attempt has run yet.");
        (await DashboardPages.Detail(page).InnerTextAsync()).Should().Contain("This job carries no trace context.");
        await Expect(page.GetByTestId("job-trace-id")).ToHaveCountAsync(0);
        (await page.GetByTestId("job-logs").InnerTextAsync()).Should().Contain(NoLogs);
        (await page.GetByTestId("job-progress").InnerTextAsync()).Should().Contain(NoProgress);
        await Expect(page.GetByTestId("job-timeline").Locator("li")).ToHaveCountAsync(1);
        await Expect(page.GetByTestId("job-error")).ToHaveCountAsync(0);
        errors.Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "REQ-309")]
    public async Task AnUnknownDeletedOrMalformedId_ShowsJobNotFound()
    {
        await using var host = await BrowserHost.StartAsync();
        var deleted = await host.InStateAsync(JobState.Succeeded);
        (await host.Store.DeleteJobAsync(deleted, "operator", Ct)).Should().NotBeNull();
        await using var context = await browser.NewContextAsync();
        var reads = new ConcurrentQueue<string>();
        context.Request += (_, request) =>
        {
            if (DashboardPages.IsJobsRead(request.Url))
            {
                reads.Enqueue(request.Url);
            }
        };

        foreach (var id in new[] { "9999999999999999999", deleted.Value })
        {
            var page = await context.NewPageAsync();
            await page.GotoAsync(host.DashboardUrl + "#/jobs/" + id);

            await Expect(page.GetByTestId("job-not-found")).ToBeVisibleAsync(DashboardPages.Visible);
            (await page.GetByTestId("job-not-found").InnerTextAsync()).Should().Contain(JobsApiChecks.UnknownJob, "the API's answer for {0}", id);
            await Expect(DashboardPages.Detail(page)).ToHaveCountAsync(0);
            await page.CloseAsync();
        }

        var malformed = await context.NewPageAsync();
        await malformed.GotoAsync(host.DashboardUrl + "#/jobs/ABC");

        await Expect(malformed.GetByTestId("job-not-found")).ToBeVisibleAsync(DashboardPages.Visible);
        reads.Distinct().Should().HaveCount(2, "a malformed id is not asked for").And.NotContain(url => url.Contains("ABC", StringComparison.Ordinal));
    }

    public static TheoryData<string> Transports => ["stream", "polling"];

    [Theory]
    [MemberData(nameof(Transports))]
    [Trait("Req", "REQ-309")]
    [Trait("Req", "REQ-315")]
    public async Task WhileThePageIsOpen_EachStateChangeShowsInTheTimelineWithoutAReload(string transport)
    {
        await using var host = await BrowserHost.StartAsync();
        var family = await host.FamilyAsync();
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
        var polls = new ConcurrentQueue<string>();
        page.Request += (_, request) =>
        {
            if (DashboardPages.IsOverview(request.Url))
            {
                polls.Enqueue(request.Url);
            }
        };
        await page.GotoAsync(JobUrl(host, family.Job));
        await DashboardPages.LoadedAsync(page, transport);
        var changes = page.GetByTestId("job-timeline").Locator("li");
        var shownBefore = await changes.CountAsync();

        var claimed = (await host.Store.ClaimJobByIdAsync(family.Job, "node-live", TimeSpan.FromMinutes(1), Ct)).Claimed!;

        await Expect(DashboardPages.LastChange(page)).ToHaveAttributeAsync("data-reason", "claimed", DashboardPages.Attribute);
        await Expect(page.GetByTestId("job-state")).ToHaveAttributeAsync("data-state", "processing", DashboardPages.Attribute);
        await Expect(page.GetByTestId("job-attempts").Locator("li[data-outcome]").Last).ToHaveAttributeAsync("data-outcome", "running", DashboardPages.Attribute);

        (await host.Store.MarkJobSucceededAsync(family.Job, claimed.LeaseToken, "node-live", null, Ct)).Should().NotBeNull();

        await Expect(DashboardPages.LastChange(page)).ToHaveAttributeAsync("data-reason", "succeeded", DashboardPages.Attribute);
        await Expect(page.GetByTestId("job-state")).ToHaveAttributeAsync("data-state", "succeeded", DashboardPages.Attribute);
        await Expect(page.GetByTestId("job-attempts").Locator("li[data-outcome]").Last).ToHaveAttributeAsync("data-outcome", "succeeded", DashboardPages.Attribute);
        await Expect(changes).ToHaveCountAsync(shownBefore + 2);
        navigations.Should().Be(1, "the page was not reloaded");
        if (transport == "stream")
        {
            polls.Should().BeEmpty("the changes came on the stream, not by polling");
        }
        else
        {
            polls.Should().NotBeEmpty();
        }
    }

    private static string JobUrl(BrowserHost host, JobId id) => host.DashboardUrl + "#/jobs/" + id.Value;

    private static string Camel(string name) => char.ToLowerInvariant(name[0]) + name[1..];

    private static ConcurrentQueue<string> Errors(IPage page)
    {
        var errors = new ConcurrentQueue<string>();
        page.Console += (_, message) =>
        {
            if (message.Type == "error")
            {
                errors.Enqueue(message.Text);
            }
        };
        page.PageError += (_, error) => errors.Enqueue(error);
        return errors;
    }
}
