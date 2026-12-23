using System.Text.Json;
using Bellhop.Dashboard.Endpoints;
using Bellhop.Jobs;
using Bellhop.Storage;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Bellhop.Dashboard.Tests.Browser;

/// <summary>
/// The dead letters page in a browser: it lists exactly the dead-lettered jobs, and the bulk requeue made from it asks to
/// confirm, shows the three counts, goes on with the rest where the server's bound stopped it, and shows the server's
/// refusals.
/// </summary>
public sealed class DeadLettersPageBrowserTests(BrowserFixture browser)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "REQ-311")]
    public async Task ThePage_ListsExactlyTheDeadLetteredJobs_NewestFirst_WithTheirCount()
    {
        await using var host = await BrowserHost.StartAsync();
        foreach (var state in Enum.GetValues<JobState>())
        {
            await host.InStateAsync(state);
            await host.InStateAsync(JobState.DeadLettered);
        }

        var dead = host.Store.ListJobs().Where(j => j.State == JobState.DeadLettered).Select(j => j.Id.Value).OrderDescending(StringComparer.Ordinal).ToList();
        await using var context = await browser.NewContextAsync();
        var page = await context.NewPageAsync();

        await page.GotoAsync(DeadLettersUrl(host));

        await Expect(Rows(page)).ToHaveCountAsync(dead.Count, new LocatorAssertionsToHaveCountOptions { Timeout = DashboardPages.Timeout });
        (await Rows(page).EvaluateAllAsync<string[]>("rows => rows.map(r => r.dataset.jobId)")).Should().Equal(dead, "exactly the dead-lettered jobs, newest first");
        await DashboardPages.ShowsAsync(page, host.Store, JobState.DeadLettered);
    }

    [Fact]
    [Trait("Req", "REQ-311")]
    [Trait("Req", "REQ-142")]
    [Trait("Req", "INV-129")]
    public async Task ABulkRequeueByQueue_AsksToConfirm_RequeuesTheMatches_AndShowsTheThreeCounts()
    {
        await using var host = await BrowserHost.StartAsync();
        var first = await OperateApiChecks.DeadLetterAsync(host.Store, "PlainJob", "mail");
        var second = await OperateApiChecks.DeadLetterAsync(host.Store, "PlainJob", "mail");
        var held = await OperateApiChecks.DeadLetterAsync(host.Store, "PlainJob", "mail", uniqueKey: "order-42");
        await host.Store.CreateJobAsync(new NewJob("PlainJob", "{}", "mail", uniqueKey: "order-42"), "client", Ct);
        var elsewhere = await OperateApiChecks.DeadLetterAsync(host.Store, "PlainJob", "reports");
        await using var context = await browser.NewContextAsync();
        var page = await context.NewPageAsync();
        await page.GotoAsync(DeadLettersUrl(host));
        await Expect(Rows(page)).ToHaveCountAsync(4, new LocatorAssertionsToHaveCountOptions { Timeout = DashboardPages.Timeout });
        var requeue = page.GetByTestId("requeue");

        await requeue.GetByLabel("Queue", new LocatorGetByLabelOptions { Exact = true }).FillAsync("mail");
        await requeue.GetByRole(AriaRole.Button, new LocatorGetByRoleOptions { Name = "Requeue dead-lettered jobs" }).ClickAsync();
        await Expect(requeue.GetByTestId("confirm")).ToContainTextAsync("Requeue every dead-lettered job in queue mail?");
        (await StateAsync(host, first)).Should().Be(JobState.DeadLettered, "nothing changes before it is confirmed");
        await requeue.GetByRole(AriaRole.Button, new LocatorGetByRoleOptions { Name = "Confirm requeue of dead-lettered jobs" }).ClickAsync();

        var result = requeue.GetByTestId("action-result").Locator("[data-requeued]");
        await Expect(result).ToHaveAttributeAsync("data-requeued", "2", DashboardPages.Attribute);
        await Expect(result).ToHaveAttributeAsync("data-skipped-state-changed", "0");
        await Expect(result).ToHaveAttributeAsync("data-skipped-key-held", "1");
        await Expect(result).ToHaveTextAsync("Requeued 2 jobs. Skipped 1 because another active job holds its unique key.");
        (await StateAsync(host, first)).Should().Be(JobState.Enqueued);
        (await StateAsync(host, second)).Should().Be(JobState.Enqueued);
        (await StateAsync(host, held)).Should().Be(JobState.DeadLettered, "a job whose unique key is held is skipped, never enqueued");
        (await StateAsync(host, elsewhere)).Should().Be(JobState.DeadLettered, "it is not in the queue requeued");
        await Expect(Rows(page)).ToHaveCountAsync(2, new LocatorAssertionsToHaveCountOptions { Timeout = DashboardPages.Timeout });
        await Expect(requeue.GetByTestId("requeue-rest")).ToHaveCountAsync(0);
    }

    [Fact]
    [Trait("Req", "REQ-311")]
    [Trait("Req", "REQ-142")]
    public async Task ARequeueThatStopsAtTheServersBound_OffersToRequeueTheRest_WhichGoesOnAfterWhereItStopped()
    {
        await using var host = await BrowserHost.StartAsync();
        for (var i = 0; i <= DashboardDeadLetters.MaxJobsPerRequest; i++)
        {
            await OperateApiChecks.DeadLetterAsync(host.Store, "PlainJob", "bulk");
        }

        await using var context = await browser.NewContextAsync();
        var page = await context.NewPageAsync();
        var bodies = new List<JsonElement>();
        page.Request += (_, request) =>
        {
            if (request.Url.EndsWith("/api/dead-letters/requeue", StringComparison.Ordinal))
            {
                using var body = JsonDocument.Parse(request.PostData!);
                lock (bodies)
                {
                    bodies.Add(body.RootElement.Clone());
                }
            }
        };
        await page.GotoAsync(DeadLettersUrl(host));
        var requeue = page.GetByTestId("requeue");
        await requeue.GetByLabel("Queue", new LocatorGetByLabelOptions { Exact = true }).FillAsync("bulk");
        await requeue.GetByRole(AriaRole.Button, new LocatorGetByRoleOptions { Name = "Requeue dead-lettered jobs" }).ClickAsync();
        await requeue.GetByRole(AriaRole.Button, new LocatorGetByRoleOptions { Name = "Confirm requeue of dead-lettered jobs" }).ClickAsync();

        var result = requeue.GetByTestId("action-result").Locator("[data-requeued]");
        await Expect(result).ToHaveAttributeAsync("data-requeued", "1000", DashboardPages.Attribute);
        await Expect(result).ToHaveAttributeAsync("data-more", "true");
        await Expect(result).ToContainTextAsync("requeue the rest to go on");
        host.Store.ListJobs().Count(j => j.State == JobState.DeadLettered).Should().Be(1);

        await requeue.GetByRole(AriaRole.Button, new LocatorGetByRoleOptions { Name = "Requeue the rest that match the same criteria" }).ClickAsync();

        await Expect(result).ToHaveAttributeAsync("data-requeued", "1", DashboardPages.Attribute);
        await Expect(result).ToHaveAttributeAsync("data-more", "false");
        await Expect(requeue.GetByTestId("requeue-rest")).ToHaveCountAsync(0);
        host.Store.ListJobs().Should().NotContain(j => j.State == JobState.DeadLettered);
        lock (bodies)
        {
            bodies.Should().HaveCount(2);
            bodies[0].TryGetProperty("after", out _).Should().BeFalse("the first run starts at the newest job");
            bodies[1].GetProperty("queue").GetString().Should().Be("bulk", "the rest is requeued by the criteria confirmed");
            bodies[1].GetProperty("after").GetString().Should().NotBeNullOrEmpty("it goes on after where the first run stopped");
        }
    }

    [Fact]
    [Trait("Req", "REQ-311")]
    public async Task ARequeueWithNoCriterion_IsNotSent_AndOneTheServerRefuses_ShowsItsReason_AndChangesNothing()
    {
        await using var host = await BrowserHost.StartAsync();
        var dead = (await host.ExamplesAsync()).DeadLettered;
        await using var context = await browser.NewContextAsync();
        var page = await context.NewPageAsync();
        var sent = 0;
        page.Request += (_, request) =>
        {
            if (request.Url.EndsWith("/api/dead-letters/requeue", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref sent);
            }
        };
        await page.GotoAsync(DeadLettersUrl(host));
        var requeue = page.GetByTestId("requeue");
        await Expect(requeue).ToBeVisibleAsync(DashboardPages.Visible);

        await requeue.GetByRole(AriaRole.Button, new LocatorGetByRoleOptions { Name = "Requeue dead-lettered jobs" }).ClickAsync();

        await Expect(requeue.GetByTestId("requeue-missing")).ToHaveTextAsync("Give at least one criterion: a name, queue, tag or dead-lettered time.");
        sent.Should().Be(0, "a requeue with no criterion is not sent");

        await requeue.GetByLabel("Dead-lettered from (UTC)").FillAsync("2026-11-21T10:00");
        await requeue.GetByLabel("Dead-lettered before (UTC)").FillAsync("2026-11-21T09:00");
        await requeue.GetByRole(AriaRole.Button, new LocatorGetByRoleOptions { Name = "Requeue dead-lettered jobs" }).ClickAsync();
        await requeue.GetByRole(AriaRole.Button, new LocatorGetByRoleOptions { Name = "Confirm requeue of dead-lettered jobs" }).ClickAsync();

        await Expect(requeue.GetByTestId("action-error")).ToHaveTextAsync(
            "The body's deadLetteredFrom is not earlier than its deadLetteredBefore, so no job could match.",
            new LocatorAssertionsToHaveTextOptions { Timeout = DashboardPages.Timeout });
        (await StateAsync(host, dead)).Should().Be(JobState.DeadLettered);
    }

    [Fact]
    [Trait("Req", "REQ-311")]
    [Trait("Req", "INV-302")]
    public async Task OnAReadOnlyDashboard_ThePageListsTheJobs_OffersNoRequeue_AndSaysWhy()
    {
        await using var host = await BrowserHost.StartAsync(dashboard: d => d.ReadOnly());
        var dead = (await host.ExamplesAsync()).DeadLettered;
        await using var context = await browser.NewContextAsync();
        var page = await context.NewPageAsync();

        await page.GotoAsync(DeadLettersUrl(host));

        await Expect(Rows(page)).ToHaveAttributeAsync("data-job-id", dead.Value, DashboardPages.Attribute);
        await Expect(page.GetByTestId("operate-note")).ToHaveTextAsync("The dashboard is read-only, so it offers no actions.");
        await Expect(page.GetByTestId("requeue")).ToHaveCountAsync(0);
    }

    [Fact]
    [Trait("Req", "REQ-316")]
    [Trait("Req", "REQ-311")]
    public async Task ADeadLetteredJobsRow_ShowsTheProgressItsLastRunReported_AndOneWithoutShowsNone()
    {
        await using var host = await BrowserHost.StartAsync();
        var reported = (await host.Store.CreateJobAsync(new NewJob("PlainJob", "{}", "mail", maxAttempts: 1), "client", Ct)).JobId;
        var run = (await host.Store.ClaimJobByIdAsync(reported, "node-a", TimeSpan.FromHours(1), Ct)).Claimed!;
        (await host.Store.SetJobProgressAsync(reported, run.LeaseToken, 0.4, "stopped part-way", Ct)).Should().BeTrue();
        (await host.Store.EndRunAsync(reported, run.LeaseToken, "node-a", RunOutcome.Failed(BrowserHost.FamilyFailure, null, JobTransitionReason.AttemptsExhausted), Ct))
            .Should().NotBeNull();
        var without = await host.InStateAsync(JobState.DeadLettered);
        await using var context = await browser.NewContextAsync();
        var page = await context.NewPageAsync();

        await page.GotoAsync(DeadLettersUrl(host));

        await Expect(Rows(page)).ToHaveCountAsync(2, new LocatorAssertionsToHaveCountOptions { Timeout = DashboardPages.Timeout });
        await Expect(Progress(page, reported).GetByTestId("jobs-progress-bar")).ToHaveJSPropertyAsync("value", 0.4);
        await Expect(Progress(page, reported)).ToHaveTextAsync("40%");
        await Expect(Progress(page, without)).ToHaveTextAsync("None");
        await Expect(Progress(page, without).GetByTestId("jobs-progress-bar")).ToHaveCountAsync(0);

        static ILocator Progress(IPage page, JobId id) =>
            DashboardPages.DeadLetters(page).Locator($"tr[data-job-id='{id.Value}'] [data-testid=jobs-progress]");
    }

    private static string DeadLettersUrl(BrowserHost host) => host.DashboardUrl + "#/dead-letters";

    private static ILocator Rows(IPage page) => DashboardPages.DeadLetters(page).Locator("tr[data-job-id]");

    private static async Task<JobState> StateAsync(BrowserHost host, JobId id) => (await host.Store.GetJobAsync(id, Ct))!.State;
}
