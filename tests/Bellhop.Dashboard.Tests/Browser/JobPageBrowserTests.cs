using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json.Nodes;
using Bellhop.Jobs;
using Bellhop.Storage;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Bellhop.Dashboard.Tests.Browser;

/// <summary>
/// A job's detail page in a browser: its payload, timeline, attempts (an interrupted one marked), parameters and trace
/// id; its captured log grouped by attempt with the cut marked, and its latest progress, markup in them shown as text;
/// a job without them; links to its parent and children that land on their pages; an unknown job; and a state change
/// shown in the timeline without a reload.
/// </summary>
public sealed class JobPageBrowserTests(BrowserFixture browser)
{
    private const string NoLogs = "No log lines were captured for this job.";
    private const string NoProgress = "No progress was reported for this job.";
    private const string Truncated =
        "The log was cut here: later lines were not kept, because it reached its size limit or they could not be stored.";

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
        await Expect(page.GetByTestId("job-error")).ToHaveCountAsync(0);
        errors.Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "REQ-309")]
    [Trait("Req", "REQ-165")]
    [Trait("Req", "REQ-166")]
    public async Task TheDetailPage_ShowsEachLogLineGroupedByAttempt_TheCutAfterTheLast_AndTheLatestProgress_WithMarkupAsText()
    {
        await using var host = await BrowserHost.StartAsync();
        var family = await host.FamilyAsync();
        var progress = (await host.Store.GetJobAsync(family.Job, Ct))!.Progress!;
        await using var context = await browser.NewContextAsync();
        var page = await context.NewPageAsync();
        var errors = Errors(page);

        await page.GotoAsync(JobUrl(host, family.Job));

        await Expect(DashboardPages.Detail(page)).ToHaveAttributeAsync("data-job-id", family.Job.Value, DashboardPages.Attribute);
        var logs = page.GetByTestId("job-logs");
        var lines = logs.GetByTestId("job-log-line");
        await Expect(lines).ToHaveCountAsync(BrowserHost.FamilyLog.Count);
        (await lines.EvaluateAllAsync<string[]>("items => items.map(i => i.dataset.attempt + ' ' + i.dataset.level)")).Should().Equal(
            ["1 information", "1 warning", "2 error"], "every line, in the order written");
        var groups = logs.Locator("div[data-attempt]");
        (await groups.Locator("h3").AllInnerTextsAsync()).Should().Equal("Attempt 1", "Attempt 2");
        (await groups.EvaluateAllAsync<int[]>("groups => groups.map(g => g.querySelectorAll('[data-testid=job-log-line]').length)")).Should().Equal(
            [2, 1], "each attempt's group holds the lines it wrote");
        for (var i = 0; i < BrowserHost.FamilyLog.Count; i++)
        {
            var written = BrowserHost.FamilyLog[i];
            var shown = lines.Nth(i);

            (await shown.Locator("time").InnerTextAsync()).Should().Be(
                written.At.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture) + " UTC", "line {0}'s time, to the millisecond", i);
            (await shown.InnerTextAsync()).Should().Contain(written.Level.ToString(), "line {0}'s level", i).And.Contain(written.Category, "line {0}'s category", i);
            (await shown.Locator(":scope > p").InnerTextAsync()).Should().Be(written.Message, "line {0}'s message, as text", i);
            (await shown.Locator("ul[aria-label=Properties] li").AllInnerTextsAsync()).Should().Equal(
                written.Properties.Select(p => $"{p.Key}={p.Value ?? "null"}"), "line {0}'s properties, in order", i);
            await Expect(shown.Locator("details")).ToHaveCountAsync(written.Exception is null ? 0 : 1);
        }

        await Expect(logs.Locator("b")).ToHaveCountAsync(0);

        var exception = lines.Nth(2).Locator("details");
        (await exception.EvaluateAsync<bool>("d => d.open")).Should().BeFalse("the exception starts collapsed");
        await Expect(exception.Locator("pre")).ToBeHiddenAsync();
        await exception.Locator("summary").ClickAsync();
        await Expect(exception.Locator("pre")).ToBeVisibleAsync(DashboardPages.Visible);
        (await exception.Locator("pre").InnerTextAsync()).Should().Be(BrowserHost.FamilyLog[2].Exception);

        var cut = logs.GetByTestId("job-log-truncated");
        await Expect(cut).ToBeVisibleAsync(DashboardPages.Visible);
        (await cut.InnerTextAsync()).Should().Contain(Truncated);
        (await page.EvaluateAsync<bool>(
            """
            () => {
              const lines = document.querySelectorAll("[data-testid=job-log-line]");
              const cut = document.querySelector("[data-testid=job-log-truncated]");
              return (lines[lines.length - 1].compareDocumentPosition(cut) & Node.DOCUMENT_POSITION_FOLLOWING) !== 0;
            }
            """)).Should().BeTrue("the cut is marked after the last line kept");
        (await logs.InnerTextAsync()).Should().NotContain(NoLogs);

        var bar = page.GetByTestId("job-progress-bar");
        (await bar.EvaluateAsync<string>("p => p.tagName")).Should().Be("PROGRESS", "a native bar");
        (await bar.EvaluateAsync<double>("p => p.value")).Should().Be(0.5);
        (await bar.EvaluateAsync<double>("p => p.max")).Should().Be(1);
        var shownProgress = await page.GetByTestId("job-progress").InnerTextAsync();
        shownProgress.Should().Contain("50%").And.Contain("during attempt 2").And.NotContain(NoProgress);
        shownProgress.Should().Contain(progress.ReportedAt.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) + " UTC", "when it was reported");
        (await page.GetByTestId("job-progress-message").InnerTextAsync()).Should().Be(BrowserHost.FamilyProgressMessage, "the message, as text");
        await Expect(page.GetByTestId("job-progress").Locator("i")).ToHaveCountAsync(0);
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
