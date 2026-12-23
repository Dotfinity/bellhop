using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Bellhop.Jobs;
using Bellhop.Storage;
using Bellhop.Tests.TestSupport;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Bellhop.Dashboard.Tests.Browser;

/// <summary>
/// A job's detail page in a browser: its payload, timeline, attempts (an interrupted one marked), parameters and trace
/// id; its captured log grouped by attempt with the cut marked, and its latest progress, markup in them shown as text;
/// a job without them; links to its parent and children that land on their pages; an unknown job; a state change
/// shown in the timeline without a reload; lines and progress arriving while the page is open, over the job's stream or
/// by polling; the search of the log, which finds no unmasked [Sensitive] value; and a job deleted while its page is open.
/// </summary>
public sealed class JobPageBrowserTests(BrowserFixture browser)
{
    private const string _linkText = "Open the <b>customer</b>";
    private const string _noLogs = "No log lines were captured for this job.";
    private const string _noProgress = "No progress was reported for this job.";
    private const string _truncated =
        "The log was cut here: later lines were not kept, because it reached its size limit or they could not be stored.";

    private static readonly LocatorAssertionsToHaveJSPropertyOptions _toHaveValue = new() { Timeout = DashboardPages.Timeout };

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
        (await cut.InnerTextAsync()).Should().Contain(_truncated);
        (await page.EvaluateAsync<bool>(
            """
            () => {
              const lines = document.querySelectorAll("[data-testid=job-log-line]");
              const cut = document.querySelector("[data-testid=job-log-truncated]");
              return (lines[lines.length - 1].compareDocumentPosition(cut) & Node.DOCUMENT_POSITION_FOLLOWING) !== 0;
            }
            """)).Should().BeTrue("the cut is marked after the last line kept");
        (await logs.InnerTextAsync()).Should().NotContain(_noLogs);

        var bar = page.GetByTestId("job-progress-bar");
        (await bar.EvaluateAsync<string>("p => p.tagName")).Should().Be("PROGRESS", "a native bar");
        (await bar.EvaluateAsync<double>("p => p.value")).Should().Be(0.5);
        (await bar.EvaluateAsync<double>("p => p.max")).Should().Be(1);
        var shownProgress = await page.GetByTestId("job-progress").InnerTextAsync();
        shownProgress.Should().Contain("50%").And.Contain("during attempt 2").And.NotContain(_noProgress);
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
        (await page.GetByTestId("job-batch").InnerTextAsync()).Should().Contain("This job is in no batch.");
        (await page.GetByTestId("job-parameters").InnerTextAsync()).Should().Contain("This job has no parameters.");
        (await page.GetByTestId("job-attempts").InnerTextAsync()).Should().Contain("No attempt has run yet.");
        (await DashboardPages.Detail(page).InnerTextAsync()).Should().Contain("This job carries no trace context.");
        await Expect(page.GetByTestId("job-trace-id")).ToHaveCountAsync(0);
        (await page.GetByTestId("job-logs").InnerTextAsync()).Should().Contain(_noLogs);
        (await page.GetByTestId("job-progress").InnerTextAsync()).Should().Contain(_noProgress);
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

        (await host.Store.EndRunAsync(family.Job, claimed.LeaseToken, "node-live", RunOutcome.Succeeded(), Ct)).Should().NotBeNull();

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

    [Fact]
    [Trait("Req", "REQ-317")]
    [Trait("Req", "REQ-309")]
    public async Task TheRelations_ShowTheParentAndBatchAboveTheJob_AndItsChildrenBelow_EachWithItsState_AndNoOtherJob()
    {
        await using var host = await BrowserHost.StartAsync();
        var family = await host.FamilyAsync();
        await using var context = await browser.NewContextAsync();
        var page = await context.NewPageAsync();
        var errors = Errors(page);

        await page.GotoAsync(JobUrl(host, family.Job));

        var graph = page.GetByTestId("job-graph");
        await Expect(graph).ToBeVisibleAsync(DashboardPages.Visible);
        await Expect(graph.GetByRole(AriaRole.Heading, new LocatorGetByRoleOptions { Name = "Relations", Exact = true })).ToBeVisibleAsync();
        var parent = page.GetByTestId("job-parent");
        await Expect(parent.Locator($"a[data-job-id='{family.Parent.Value}']")).ToBeVisibleAsync();
        await Expect(parent.Locator("[data-state]")).ToHaveAttributeAsync("data-state", "enqueued");
        await Expect(parent).ToContainTextAsync("Created this job");
        var batch = page.GetByTestId("job-batch");
        await Expect(batch).ToContainTextAsync(BrowserHost.FamilyBatchName);
        await Expect(batch).ToContainTextAsync(family.BatchId);
        await Expect(batch).ToContainTextAsync("2 members");
        await Expect(batch).ToContainTextAsync("This job is a member");
        await Expect(batch.Locator("[data-batch-state]")).ToHaveAttributeAsync("data-batch-state", "open");
        await Expect(batch.Locator("[data-batch-state]")).ToHaveTextAsync("Open");
        await Expect(ThisJob(page).Locator("[data-state]")).ToHaveAttributeAsync("data-state", "enqueued");
        await Expect(ThisJob(page)).ToContainTextAsync(family.Job.Value);
        await Expect(ThisJob(page).Locator("a")).ToHaveCountAsync(0);
        await Expect(graph).ToContainTextAsync("Created by this job or continuing it");
        foreach (var child in family.Children)
        {
            var item = page.GetByTestId("job-children").Locator("li").Filter(new LocatorFilterOptions { Has = page.Locator($"a[data-job-id='{child.Value}']") });
            await Expect(item.Locator("[data-state]")).ToHaveAttributeAsync("data-state", "enqueued");
        }

        (await graph.Locator("a[data-job-id]").EvaluateAllAsync<string[]>("links => links.map(a => a.dataset.jobId)")).Should().BeEquivalentTo(
            [family.Parent.Value, .. family.Children.Select(c => c.Value)], "the graph links to the parent and the children, and to no other job, not the batch's other member");
        (await graph.InnerTextAsync()).Should().NotContain(family.Sibling.Value, "a batch is one node; its members are not listed");
        var parentTop = (await parent.BoundingBoxAsync())!.Y;
        var batchTop = (await batch.BoundingBoxAsync())!.Y;
        var jobTop = (await ThisJob(page).BoundingBoxAsync())!.Y;
        var childrenTop = (await page.GetByTestId("job-children").BoundingBoxAsync())!.Y;
        (parentTop < jobTop && batchTop < jobTop && jobTop < childrenTop).Should().BeTrue("the parent and the batch are above the job, its children below");
        errors.Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "REQ-317")]
    public async Task EachEdge_SaysHowTheJobIsRelated_AndAParentOrBatchNoLongerStored_ShowsItsIdAsSuch()
    {
        await using var host = await BrowserHost.StartAsync();
        var parent = await host.InStateAsync(JobState.Enqueued);
        var continuations = new Dictionary<ContinuationCondition, JobId>();
        foreach (var condition in new[] { ContinuationCondition.OnSuccess, ContinuationCondition.OnFailure, ContinuationCondition.OnCompletion })
        {
            continuations[condition] = (await host.Store.CreateContinuationAsync(new NewJob("PlainJob", "{}", "default", parentId: parent), condition, "client", Ct))!.JobId;
        }

        var batch = await host.Store.CreateBatchAsync(
            new NewBatch(
                "nightly-export",
                [new NewJob("PlainJob", "{}", $"q-{Guid.NewGuid():N}")],
                [
                    new NewBatchContinuation(new NewJob("PlainJob", "{}", "default"), ContinuationCondition.OnBatchSucceeded),
                    new NewBatchContinuation(new NewJob("PlainJob", "{}", "default"), ContinuationCondition.OnBatchCompleted),
                ]),
            "client",
            Ct);
        var gone = await host.InStateAsync(JobState.Enqueued);
        var orphan = (await host.Store.CreateJobAsync(new NewJob("PlainJob", "{}", "default", parentId: gone), "client", Ct)).JobId;
        (await host.Store.DeleteJobAsync(gone, "operator", Ct)).Should().NotBeNull();
        await using var context = await browser.NewContextAsync();

        foreach (var (id, part, edge) in new (JobId, string, string)[]
        {
            (continuations[ContinuationCondition.OnSuccess], "job-parent", "This job continues it on success"),
            (continuations[ContinuationCondition.OnFailure], "job-parent", "This job continues it on failure"),
            (continuations[ContinuationCondition.OnCompletion], "job-parent", "This job continues it on completion"),
            (batch.Continuations[0].JobId, "job-batch", "This job continues the batch when it succeeds"),
            (batch.Continuations[1].JobId, "job-batch", "This job continues the batch when it completes"),
            (batch.Members[0].JobId, "job-batch", "This job is a member"),
        })
        {
            var page = await context.NewPageAsync();
            await page.GotoAsync(JobUrl(host, id));

            await Expect(page.GetByTestId(part)).ToContainTextAsync(edge, new LocatorAssertionsToContainTextOptions { Timeout = DashboardPages.Timeout });
            await page.CloseAsync();
        }

        var orphanPage = await context.NewPageAsync();
        await orphanPage.GotoAsync(JobUrl(host, orphan));
        var goneParent = orphanPage.GetByTestId("job-parent");
        await Expect(goneParent).ToContainTextAsync("no longer stored", new LocatorAssertionsToContainTextOptions { Timeout = DashboardPages.Timeout });
        await Expect(goneParent).ToContainTextAsync(gone.Value);
        await Expect(goneParent.Locator("a")).ToHaveCountAsync(0);

        var member = (await host.Store.ClaimJobByIdAsync(batch.Members[0].JobId, "node-a", TimeSpan.FromHours(1), Ct)).Claimed!;
        (await host.Store.EndRunAsync(member.Job.Id, member.LeaseToken, "node-a", RunOutcome.Succeeded(), Ct)).Should().NotBeNull();
        host.Clock.Jump(TimeSpan.FromSeconds(2));
        (await host.Store.RemoveExpiredBatchesAsync(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1), 10, "cleaner", Ct))
            .Should().ContainSingle("the batch succeeded, past its retention");
        var removedPage = await context.NewPageAsync();
        await removedPage.GotoAsync(JobUrl(host, batch.Continuations[0].JobId));
        var removed = removedPage.GetByTestId("job-batch");
        await Expect(removed).ToContainTextAsync("no longer stored", new LocatorAssertionsToContainTextOptions { Timeout = DashboardPages.Timeout });
        await Expect(removed).ToContainTextAsync(batch.BatchId!);
        await Expect(removed.Locator("[data-batch-state]")).ToHaveCountAsync(0);
        await Expect(removed).Not.ToContainTextAsync("nightly-export");
    }

    [Fact]
    [Trait("Req", "REQ-317")]
    [Trait("Req", "REQ-315")]
    public async Task ARelatedJobsStateChange_ShowsInTheGraphWithoutAReload()
    {
        await using var host = await BrowserHost.StartAsync();
        var family = await host.FamilyAsync();
        await using var context = await browser.NewContextAsync();
        var page = await context.NewPageAsync();
        var navigations = Navigations(page);
        await page.GotoAsync(JobUrl(host, family.Job));
        var parent = page.GetByTestId("job-parent").Locator("[data-state]");
        await Expect(parent).ToHaveAttributeAsync("data-state", "enqueued", DashboardPages.Attribute);

        await host.Store.ClaimJobByIdAsync(family.Parent, "node-live", TimeSpan.FromHours(1), Ct);

        await Expect(parent).ToHaveAttributeAsync("data-state", "processing", DashboardPages.Attribute);

        await host.Store.ClaimJobByIdAsync(family.Children[0], "node-live", TimeSpan.FromHours(1), Ct);

        var child = page.GetByTestId("job-children").Locator("li").Filter(new LocatorFilterOptions { Has = page.Locator($"a[data-job-id='{family.Children[0].Value}']") });
        await Expect(child.Locator("[data-state]")).ToHaveAttributeAsync("data-state", "processing", DashboardPages.Attribute);

        foreach (var member in new[] { family.Job, family.Sibling })
        {
            var run = (await host.Store.ClaimJobByIdAsync(member, "node-live", TimeSpan.FromHours(1), Ct)).Claimed!;
            (await host.Store.EndRunAsync(member, run.LeaseToken, "node-live", RunOutcome.Succeeded(), Ct)).Should().NotBeNull();
        }

        await Expect(page.GetByTestId("job-batch").Locator("[data-batch-state]")).ToHaveAttributeAsync("data-batch-state", "succeeded", DashboardPages.Attribute);
        await Expect(ThisJob(page).Locator("[data-state]")).ToHaveAttributeAsync("data-state", "succeeded");
        navigations().Should().Be(1, "the page was not reloaded");
    }

    [Fact]
    [Trait("Req", "REQ-317")]
    public async Task AtPhoneWidth_TheJobPageWithItsRelations_HasNoHorizontalScroll()
    {
        await using var host = await BrowserHost.StartAsync();
        var family = await host.FamilyAsync();
        await using var context = await browser.NewContextAsync(new BrowserNewContextOptions { ViewportSize = new ViewportSize { Width = 375, Height = 812 } });
        var page = await context.NewPageAsync();

        await page.GotoAsync(JobUrl(host, family.Job));

        await Expect(page.GetByTestId("job-batch").Locator("[data-batch-state]")).ToBeVisibleAsync(DashboardPages.Visible);
        await Expect(page.GetByTestId("job-children").Locator("a[data-job-id]")).ToHaveCountAsync(family.Children.Count);
        var widths = await page.EvaluateAsync<int[]>("() => [document.scrollingElement.scrollWidth, document.scrollingElement.clientWidth]");
        widths[1].Should().Be(375, "the viewport is a phone's");
        widths[0].Should().BeLessThanOrEqualTo(widths[1], "the page fits a 375 px wide screen without scrolling sideways");
    }

    [Fact]
    [Trait("Req", "REQ-318")]
    public async Task AJobWithALink_ShowsItsAnchor_WithTheRegisteredTextTheComputedUrlAndNoOpener_AndAJobWithoutShowsNone()
    {
        await using var host = await StartLinkedAsync();
        var linked = await LinkedJobAsync(host, "ana+vip@example.com");
        var other = await LinkedJobAsync(host, "bo@example.com");
        var plain = await host.InStateAsync(JobState.Enqueued);
        await using var context = await browser.NewContextAsync();
        var page = await context.NewPageAsync();

        foreach (var (id, email) in new[] { (linked, "ana+vip@example.com"), (other, "bo@example.com") })
        {
            await page.GotoAsync(JobUrl(host, id));

            var link = page.GetByTestId("job-link");
            await Expect(link).ToHaveTextAsync(_linkText, new LocatorAssertionsToHaveTextOptions { Timeout = DashboardPages.Timeout });
            await Expect(link).ToHaveAttributeAsync("href", "https://crm.example/customers/" + Uri.EscapeDataString(email));
            await Expect(link).ToHaveAttributeAsync("rel", "noopener noreferrer");
            (await link.EvaluateAsync<string>("a => a.tagName")).Should().Be("A");
        }

        await page.GotoAsync(JobUrl(host, plain));
        await Expect(DashboardPages.Detail(page)).ToHaveAttributeAsync("data-job-id", plain.Value, DashboardPages.Attribute);
        await Expect(page.GetByTestId("job-link")).ToHaveCountAsync(0);
    }

    /// <summary>A host whose dashboard links each welcome job to the customer it is for.</summary>
    internal static Task<BrowserHost> StartLinkedAsync() =>
        BrowserHost.StartAsync(dashboard: d => d.AddJobLink<SendWelcomeEmail>(_linkText, job => new Uri("https://crm.example/customers/" + Uri.EscapeDataString(job.Email))));

    /// <summary>A welcome job stored for <paramref name="email"/>, whose page shows a link.</summary>
    internal static async Task<JobId> LinkedJobAsync(BrowserHost host, string email) =>
        (await host.Store.CreateJobAsync(new NewJob("send-welcome-email", JsonSerializer.Serialize(new SendWelcomeEmail(email)), "default"), "client", Ct)).JobId;

    /// <summary>The graph's node of the job itself, between its parent and batch and its children.</summary>
    private static ILocator ThisJob(IPage page) =>
        page.GetByTestId("job-graph").Locator("xpath=.//h3[normalize-space()='This job']/..");

    /// <summary>How the page gets the job's updates: its stream, or polling where the stream is unavailable.</summary>
    public static TheoryData<string> JobTransports => ["stream", "no EventSource", "stream refused"];

    [Theory]
    [MemberData(nameof(JobTransports))]
    [Trait("Req", "REQ-316")]
    [Trait("Req", "REQ-315")]
    public async Task WhileThePageIsOpen_ALineWrittenAndAProgressReported_ShowWithoutAReload(string transport)
    {
        await using var host = await BrowserHost.StartAsync();
        var (id, run) = await ProcessingAsync(host, Line("the export started"));
        (await host.Store.SetJobProgressAsync(id, run.LeaseToken, 0.2, "starting", Ct)).Should().BeTrue();
        await using var context = await browser.NewContextAsync();
        await RefuseStreamAsync(context, transport);
        var page = await context.NewPageAsync();
        var errors = Errors(page);
        var navigations = Navigations(page);
        var (reads, streams) = JobRequests(page);
        await page.GotoAsync(JobUrl(host, id));
        await Expect(LogLines(page)).ToHaveCountAsync(1, new LocatorAssertionsToHaveCountOptions { Timeout = DashboardPages.Timeout });
        await Expect(page.GetByTestId("job-progress-bar")).ToHaveJSPropertyAsync("value", 0.2, _toHaveValue);

        await AppendAsync(host, id, run, Line("the export wrote 500 rows"));

        await Expect(LogLines(page)).ToHaveCountAsync(2, new LocatorAssertionsToHaveCountOptions { Timeout = DashboardPages.Timeout });
        await Expect(LogLines(page).Last.Locator(":scope > p")).ToHaveTextAsync("the export wrote 500 rows");

        (await host.Store.SetJobProgressAsync(id, run.LeaseToken, 0.7, "most of the rows", Ct)).Should().BeTrue();

        await Expect(page.GetByTestId("job-progress-bar")).ToHaveJSPropertyAsync("value", 0.7, _toHaveValue);
        await Expect(page.GetByTestId("job-progress-message")).ToHaveTextAsync("most of the rows");
        await Expect(page.GetByTestId("job-progress")).ToContainTextAsync("70%");
        navigations().Should().Be(1, "the page was not reloaded");
        if (transport == "stream")
        {
            reads.Should().BeEmpty("the job came on its stream, not by reading its detail");
            streams.Should().ContainSingle("the page opened the job's stream once and kept it");
        }
        else
        {
            reads.Should().NotBeEmpty("where the stream is unavailable, the page reads the job's detail");
        }

        await Expect(page.GetByTestId("job-error")).ToHaveCountAsync(0);

        // The browser reports the refused stream's 503 itself; nothing else may fail.
        errors.Where(e => transport != "stream refused" || !e.Contains("503", StringComparison.Ordinal)).Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "REQ-316")]
    [Trait("Req", "INV-126")]
    public async Task TheSearch_ShowsOnlyTheLinesContainingTheText_WithoutCase_InTheirMessageCategoryPropertiesOrException_AndSaysHowMany()
    {
        await using var host = await BrowserHost.StartAsync();
        var (id, run) = await ProcessingAsync(
            host,
            Line("Exporting rows", properties: [new("Customer", "ACME-42")]),
            Line("the mail server is slow", category: "Mail.Client"),
            Line("the send failed", exception: "System.TimeoutException: the Gateway timed out"));
        await using var context = await browser.NewContextAsync();
        var page = await context.NewPageAsync();
        await page.GotoAsync(JobUrl(host, id));
        await Expect(LogLines(page)).ToHaveCountAsync(3, new LocatorAssertionsToHaveCountOptions { Timeout = DashboardPages.Timeout });
        await Expect(SearchStatus(page)).ToHaveTextAsync("");

        foreach (var (search, shown, status) in new (string, string[], string)[]
        {
            ("acme", ["Exporting rows"], "1 of 3 lines contain “acme”."),
            ("customer", ["Exporting rows"], "1 of 3 lines contain “customer”."),
            ("MAIL.client", ["the mail server is slow"], "1 of 3 lines contain “MAIL.client”."),
            ("gateway", ["the send failed"], "1 of 3 lines contain “gateway”."),
            ("THE", ["the mail server is slow", "the send failed"], "2 of 3 lines contain “THE”."),
            ("no such text", [], "No line contains “no such text”."),
        })
        {
            await Search(page).FillAsync(search);

            await Expect(SearchStatus(page)).ToHaveTextAsync(status);
            await Expect(LogLines(page)).ToHaveCountAsync(shown.Length);
            (await LogLines(page).Locator(":scope > p").AllInnerTextsAsync()).Should().Equal(shown, "the lines that contain \"{0}\", in any case", search);
        }

        await Search(page).FillAsync("acme");
        await AppendAsync(host, id, run, truncated: true, Line("ACME's invoice was sent"), Line("an unrelated line"));

        await Expect(SearchStatus(page)).ToHaveTextAsync("2 of 5 lines contain “acme”.", new LocatorAssertionsToHaveTextOptions { Timeout = DashboardPages.Timeout });
        (await LogLines(page).Locator(":scope > p").AllInnerTextsAsync()).Should().Equal(
            ["Exporting rows", "ACME's invoice was sent"], "a line that arrives while the search is typed shows when it matches");
        await Expect(page.GetByTestId("job-log-truncated")).ToBeVisibleAsync(DashboardPages.Visible);

        (await host.Store.EndRunAsync(id, run.LeaseToken, "node-a", RunOutcome.Succeeded(), Ct)).Should().NotBeNull();
        await Expect(page.GetByTestId("job-state")).ToHaveAttributeAsync("data-state", "succeeded", DashboardPages.Attribute);
        await Search(page).FillAsync("");

        await Expect(LogLines(page)).ToHaveCountAsync(5);
        await Expect(SearchStatus(page)).ToHaveTextAsync("");
        await Expect(page.GetByTestId("job-log-truncated")).ToBeVisibleAsync();
        (await page.EvaluateAsync<bool>(
            """
            () => {
              const lines = document.querySelectorAll("[data-testid=job-log-line]");
              const cut = document.querySelector("[data-testid=job-log-truncated]");
              return (lines[lines.length - 1].compareDocumentPosition(cut) & Node.DOCUMENT_POSITION_FOLLOWING) !== 0;
            }
            """)).Should().BeTrue("the finished job shows every line, then the cut");
    }

    [Fact]
    [Trait("Req", "REQ-316")]
    [Trait("Req", "INV-124")]
    public async Task SearchingForAnUnmaskedSensitiveValue_FindsNothing_WhileTheLineShowsTheMaskInItsPlace()
    {
        const string Key = "brw-key-5d1e";
        await using var host = await BrowserHost.StartAsync(bellhop: b => b.AddSensitiveJobs(new SensitiveScript()));
        var payload = JsonSerializer.Serialize(new SensitiveJob("browser", "visible-name", Key, 70123, new SensitiveLogin("visible-user", "brw-pw-77")));
        var id = (await host.Store.CreateJobAsync(new NewJob(SensitiveJob.StoredName, payload, "default"), "client", Ct)).JobId;
        var run = (await host.Store.ClaimJobByIdAsync(id, "node-a", TimeSpan.FromHours(1), Ct)).Claimed!;
        await AppendAsync(host, id, run, Line($"charging with {Key}", properties: [new("Key", Key)]), Line("visible-user signed in"));
        await using var context = await browser.NewContextAsync();
        var page = await context.NewPageAsync();
        await page.GotoAsync(JobUrl(host, id));
        await Expect(LogLines(page)).ToHaveCountAsync(2, new LocatorAssertionsToHaveCountOptions { Timeout = DashboardPages.Timeout });

        await Search(page).FillAsync(Key);

        await Expect(SearchStatus(page)).ToHaveTextAsync($"No line contains “{Key}”.");
        await Expect(LogLines(page)).ToHaveCountAsync(0);

        await Search(page).FillAsync("charging");

        await Expect(LogLines(page)).ToHaveCountAsync(1);
        await Expect(LogLines(page).First.Locator(":scope > p")).ToHaveTextAsync("charging with ***");
        (await LogLines(page).First.Locator("ul[aria-label=Properties] li").AllInnerTextsAsync()).Should().Equal(["Key=***"]);
        (await page.Locator("body").InnerTextAsync()).Should().NotContain(Key, "the value is on no part of the page");

        await Search(page).FillAsync("brw-");
        await Expect(SearchStatus(page)).ToHaveTextAsync("No line contains “brw-”.", new LocatorAssertionsToHaveTextOptions { Timeout = DashboardPages.Timeout });
    }

    [Theory]
    [MemberData(nameof(JobTransports))]
    [Trait("Req", "REQ-316")]
    [Trait("Req", "REQ-309")]
    public async Task AJobDeletedWhileItsPageIsOpen_EndsInJobNotFound(string transport)
    {
        await using var host = await BrowserHost.StartAsync();
        var id = await host.InStateAsync(JobState.Succeeded);
        await using var context = await browser.NewContextAsync();
        await RefuseStreamAsync(context, transport);
        var page = await context.NewPageAsync();
        await page.GotoAsync(JobUrl(host, id));
        await Expect(DashboardPages.Detail(page)).ToHaveAttributeAsync("data-job-id", id.Value, DashboardPages.Attribute);

        (await host.Store.DeleteJobAsync(id, "operator", Ct)).Should().NotBeNull();

        await Expect(page.GetByTestId("job-not-found")).ToBeVisibleAsync(DashboardPages.Visible);
        (await page.GetByTestId("job-not-found").InnerTextAsync()).Should().Contain(JobsApiChecks.UnknownJob);
        await Expect(DashboardPages.Detail(page)).ToHaveCountAsync(0);
    }

    private static ILocator LogLines(IPage page) => page.GetByTestId("job-logs").GetByTestId("job-log-line");

    private static ILocator Search(IPage page) => page.GetByTestId("job-log-search");

    private static ILocator SearchStatus(IPage page) => page.GetByTestId("job-log-search-status");

    private static JobLogLine Line(
        string message, string category = "Billing.Export", IReadOnlyList<KeyValuePair<string, string?>>? properties = null, string? exception = null) => new()
        {
            At = new DateTimeOffset(2026, 11, 10, 9, 0, 0, TimeSpan.Zero),
            Level = exception is null ? Microsoft.Extensions.Logging.LogLevel.Information : Microsoft.Extensions.Logging.LogLevel.Error,
            Category = category,
            Message = message,
            Properties = properties ?? [],
            Exception = exception,
            Attempt = 1,
        };

    /// <summary>A job claimed through the store under a lease no test outlasts, whose run appended <paramref name="lines"/>.</summary>
    private static async Task<(JobId Id, ClaimedJob Run)> ProcessingAsync(BrowserHost host, params JobLogLine[] lines)
    {
        var id = (await host.Store.CreateJobAsync(new NewJob("PlainJob", "{}", $"q-{Guid.NewGuid():N}"), "client", Ct)).JobId;
        var run = (await host.Store.ClaimJobByIdAsync(id, "node-a", TimeSpan.FromHours(1), Ct)).Claimed!;
        await AppendAsync(host, id, run, lines);
        return (id, run);
    }

    private static Task AppendAsync(BrowserHost host, JobId id, ClaimedJob run, params JobLogLine[] lines) => AppendAsync(host, id, run, false, lines);

    private static async Task AppendAsync(BrowserHost host, JobId id, ClaimedJob run, bool truncated, params JobLogLine[] lines) =>
        (await host.Store.AppendJobLogAsync(id, run.LeaseToken, new JobLogAppend { Lines = lines, Truncated = truncated, Limit = 1024 * 1024 }, Ct))
            .Should().Be(truncated ? JobLogAppendOutcome.Truncated : JobLogAppendOutcome.Appended);

    /// <summary>Makes the job's stream unavailable as <paramref name="transport"/> says, so the page has to poll.</summary>
    private static async Task RefuseStreamAsync(IBrowserContext context, string transport)
    {
        switch (transport)
        {
            case "no EventSource":
                await context.AddInitScriptAsync("delete window.EventSource;");
                break;
            case "stream refused":
                await context.RouteAsync("**/api/jobs/*/events", route => route.FulfillAsync(new RouteFulfillOptions { Status = 503 }));
                break;
        }
    }

    /// <summary>The page's reads of a job's detail and the job streams it opened, as they are requested.</summary>
    private static (ConcurrentQueue<string> Reads, ConcurrentQueue<string> Streams) JobRequests(IPage page)
    {
        var reads = new ConcurrentQueue<string>();
        var streams = new ConcurrentQueue<string>();
        page.Request += (_, request) =>
        {
            var path = new Uri(request.Url).AbsolutePath;
            if (path.Contains("/api/jobs/", StringComparison.Ordinal))
            {
                (path.EndsWith("/events", StringComparison.Ordinal) ? streams : reads).Enqueue(request.Url);
            }
        };
        return (reads, streams);
    }

    private static Func<int> Navigations(IPage page)
    {
        var navigations = 0;
        page.FrameNavigated += (_, frame) =>
        {
            if (frame == page.MainFrame)
            {
                Interlocked.Increment(ref navigations);
            }
        };
        return () => Volatile.Read(ref navigations);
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
