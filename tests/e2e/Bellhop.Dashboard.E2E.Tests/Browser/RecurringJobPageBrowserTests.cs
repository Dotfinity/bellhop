using Bellhop.Jobs;
using Bellhop.Scheduling;
using Bellhop.Storage;
using Bellhop.Tests.TestSupport;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Bellhop.Dashboard.Tests.Browser;

/// <summary>
/// A recurring job's page in a browser: its misfire, overlap and validity-window settings, and its latest occurrences
/// newest first with what each came to and how long its job's last attempt ran; reached from the job's name on the
/// recurring page, under a name that needs encoding.
/// </summary>
public sealed class RecurringJobPageBrowserTests(BrowserFixture browser)
{
    /// <summary>A name with a slash, a space and a '#', each of which a page address must encode.</summary>
    private const string _name = "reports/daily #1";

    private const string _node = "page-node";

    private static readonly TimeSpan _lease = TimeSpan.FromHours(1);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "REQ-329")]
    [Trait("Req", "INV-202")]
    [Trait("Req", "REQ-222")]
    [Trait("Req", "REQ-223")]
    public async Task ThePage_ShowsTheSettings_AndTheOccurrencesNewestFirst_WithOutcomeJobAndDuration_AndShowsANewOneAsItComes()
    {
        await using var host = await BrowserHost.StartAsync();
        await host.Recurring.AddAsync(
            _name,
            "30 2 * * *",
            new SendWelcomeEmail("daily@example.com"),
            new RecurringJobOptions
            {
                TimeMode = TimeMode.Local,
                TimeZone = "Europe/Berlin",
                MisfirePolicy = MisfirePolicy.RunAll,
                MaxRunAllOccurrences = 3,
                OverlapPolicy = OverlapPolicy.Queue,
                MaxQueuedOccurrences = 2,
                ActiveFrom = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero),
                ActiveUntil = new DateTimeOffset(2030, 7, 1, 0, 0, 0, TimeSpan.Zero),
            },
            Ct);
        var succeeded = await StartedAsync(host, OverlapPolicy.Skip);
        await RunAsync(host, succeeded, TimeSpan.FromSeconds(2.5), failed: false);
        var roundedUp = await StartedAsync(host, OverlapPolicy.Skip);
        await RunAsync(host, roundedUp, TimeSpan.FromSeconds(59.96), failed: false);
        var deadLettered = await StartedAsync(host, OverlapPolicy.Skip);
        await RunAsync(host, deadLettered, TimeSpan.FromSeconds(75), failed: true);
        var processing = await StartedAsync(host, OverlapPolicy.Allow);
        (await host.Store.ClaimJobByIdAsync(processing.JobId!, _node, _lease, Ct)).Claimed.Should().NotBeNull();
        var skipped = await DecidedAsync(host, OverlapPolicy.Skip);
        var waiting = await DecidedAsync(host, OverlapPolicy.Queue);
        await using var context = await browser.NewContextAsync();
        var page = await context.NewPageAsync();

        await page.GotoAsync(host.DashboardUrl + "#/recurring/" + Uri.EscapeDataString(_name));

        await Expect(page.GetByTestId("recurring-job-name")).ToHaveTextAsync(_name, new LocatorAssertionsToHaveTextOptions { Timeout = DashboardPages.Timeout });
        var settings = page.GetByTestId("recurring-settings");
        await Expect(settings.GetByTestId("setting-misfire")).ToHaveTextAsync("RunAll, at most 3", new LocatorAssertionsToHaveTextOptions { Timeout = DashboardPages.Timeout });
        await Expect(settings.GetByTestId("setting-overlap")).ToHaveTextAsync("Queue, at most 2 waiting");
        await Expect(settings.GetByTestId("setting-window")).ToHaveTextAsync(
            "From 2026-01-01 01:00 +01:00 (Europe/Berlin) until 2030-07-01 02:00 +02:00 (Europe/Berlin)");
        await Expect(settings.GetByTestId("schedule")).ToHaveTextAsync("30 2 * * *");
        await Expect(settings.GetByTestId("time-zone")).ToHaveTextAsync("Europe/Berlin");
        var rows = page.GetByTestId("occurrence-history").Locator("tr[data-occurrence]");
        await Expect(rows).ToHaveCountAsync(6, new LocatorAssertionsToHaveCountOptions { Timeout = DashboardPages.Timeout });
        (await rows.EvaluateAllAsync<string[]>("rows => rows.map(r => r.dataset.occurrence)")).Should().Equal(
            [.. new[] { waiting, skipped, processing.Id, deadLettered.Id, roundedUp.Id, succeeded.Id }.Select(id => id.ToString(System.Globalization.CultureInfo.InvariantCulture))],
            "newest first");
        (await rows.EvaluateAllAsync<string[]>("rows => rows.map(r => r.dataset.outcome)")).Should().Equal(
            "waiting", "skipped", "unfinished", "deadLettered", "succeeded", "succeeded");
        (await rows.GetByTestId("occurrence-outcome").AllInnerTextsAsync()).Select(t => t.Trim()).Should().Equal(
            "Waiting for the earlier occurrences to finish",
            "Skipped because an earlier occurrence was still waiting or running (overlap policy Skip)",
            "Processing",
            "Dead-lettered",
            "Succeeded",
            "Succeeded");
        await Expect(Row(page, succeeded.Id).GetByTestId("occurrence-duration")).ToHaveTextAsync("2.5 s");
        await Expect(Row(page, roundedUp.Id).GetByTestId("occurrence-duration")).ToHaveTextAsync("1 min");
        await Expect(Row(page, deadLettered.Id).GetByTestId("occurrence-duration")).ToHaveTextAsync("1 min 15 s");
        foreach (var id in new[] { waiting, skipped, processing.Id })
        {
            await Expect(Row(page, id).GetByTestId("occurrence-duration")).ToContainTextAsync("None");
        }

        await Expect(Row(page, deadLettered.Id).GetByRole(AriaRole.Link)).ToHaveAttributeAsync("href", "#/jobs/" + deadLettered.JobId!.Value);
        await Expect(Row(page, waiting).GetByRole(AriaRole.Link)).ToHaveCountAsync(0);

        var next = await StartedAsync(host, OverlapPolicy.Allow);

        await Expect(rows).ToHaveCountAsync(7, new LocatorAssertionsToHaveCountOptions { Timeout = DashboardPages.Timeout });
        await Expect(rows.First).ToHaveAttributeAsync("data-occurrence", next.Id.ToString(System.Globalization.CultureInfo.InvariantCulture));
        await Expect(rows.First).ToHaveAttributeAsync("data-outcome", "unfinished");
    }

    [Fact]
    [Trait("Req", "REQ-329")]
    [Trait("Req", "REQ-310")]
    [Trait("Req", "REQ-201")]
    public async Task TheJobsNameOnTheRecurringPage_OpensItsPage_WhichShowsDefaultsAndNoOccurrence_AndAJobNoLongerStoredSaysSo()
    {
        await using var host = await BrowserHost.StartAsync();
        await host.Recurring.AddAsync(_name, "0 * * * *", new SendWelcomeEmail("daily@example.com"), ct: Ct);
        await host.Recurring.AddAsync("other", "0 * * * *", new SendWelcomeEmail("other@example.com"), ct: Ct);
        await using var context = await browser.NewContextAsync();
        var page = await context.NewPageAsync();
        await page.GotoAsync(host.DashboardUrl + "#/recurring");

        await page.Locator($"[data-recurring='{_name}']").GetByTestId("recurring-job-link").ClickAsync();

        await Expect(page.GetByTestId("recurring-job-name")).ToHaveTextAsync(_name, new LocatorAssertionsToHaveTextOptions { Timeout = DashboardPages.Timeout });
        new Uri(page.Url).Fragment.Should().Be("#/recurring/reports%2Fdaily%20%231", "the name is encoded whole");
        await Expect(page.GetByTestId("setting-misfire")).ToHaveTextAsync("RunOnce", new LocatorAssertionsToHaveTextOptions { Timeout = DashboardPages.Timeout });
        await Expect(page.GetByTestId("setting-overlap")).ToHaveTextAsync("Skip");
        await Expect(page.GetByTestId("setting-window")).ToHaveTextAsync("None");
        await Expect(page.GetByTestId("occurrence-history-empty")).ToBeVisibleAsync(DashboardPages.Visible);
        await Expect(page.Locator("nav a[aria-current=page]")).ToHaveAttributeAsync("href", "#/recurring");

        var occurrence = await StartedAsync(host, OverlapPolicy.Skip);
        (await host.Recurring.RemoveAsync(_name, Ct)).Should().BeTrue();
        await page.ReloadAsync();

        await Expect(page.GetByTestId("recurring-job-gone")).ToBeVisibleAsync(DashboardPages.Visible);
        await Expect(page.GetByTestId("recurring-settings")).ToHaveCountAsync(0);
        await Expect(page.GetByTestId("occurrence-history").Locator("tr[data-occurrence]")).ToHaveAttributeAsync(
            "data-occurrence", occurrence.Id.ToString(System.Globalization.CultureInfo.InvariantCulture), DashboardPages.Attribute);
    }

    [Fact]
    [Trait("Req", "REQ-329")]
    public async Task AnOccurrenceWhoseJobIsNoLongerStored_ShowsTheJobsIdAsText_NotAsALinkToAPageThatCannotFindIt()
    {
        await using var host = await BrowserHost.StartAsync();
        await host.Recurring.AddAsync(_name, "0 * * * *", new SendWelcomeEmail("daily@example.com"), ct: Ct);
        var removed = await StartedAsync(host, OverlapPolicy.Skip);
        await RunAsync(host, removed, TimeSpan.FromSeconds(4), failed: false);
        (await host.Store.DeleteJobAsync(removed.JobId!, _node, Ct)).Should().NotBeNull();
        var kept = await StartedAsync(host, OverlapPolicy.Skip);
        await using var context = await browser.NewContextAsync();
        var page = await context.NewPageAsync();

        await page.GotoAsync(host.DashboardUrl + "#/recurring/" + Uri.EscapeDataString(_name));

        var row = Row(page, removed.Id);
        await Expect(row).ToHaveAttributeAsync("data-outcome", "jobRemoved", DashboardPages.Attribute);
        await Expect(row.GetByTestId("occurrence-outcome")).ToHaveTextAsync("Job no longer stored");
        await Expect(row).ToContainTextAsync(removed.JobId!.Value);
        await Expect(row.GetByRole(AriaRole.Link)).ToHaveCountAsync(0);
        await Expect(row.GetByTestId("occurrence-duration")).ToContainTextAsync("None");
        await Expect(Row(page, kept.Id).GetByRole(AriaRole.Link)).ToHaveAttributeAsync(
            "href", "#/jobs/" + kept.JobId!.Value);
    }

    private static ILocator Row(IPage page, long id) =>
        page.Locator($"tr[data-occurrence='{id.ToString(System.Globalization.CultureInfo.InvariantCulture)}']");

    private static NewOccurrence Occurrence(OverlapPolicy policy) =>
        new(_name, new NewJob(OperateApiChecks.WelcomeJob, "{\"Email\":\"daily@example.com\"}", "default", maxAttempts: 1), policy, maxQueuedOccurrences: 1);

    private static async Task<RecurringOccurrence> StartedAsync(BrowserHost host, OverlapPolicy policy)
    {
        var occurrence = (await host.Store.CreateOccurrenceAsync(Occurrence(policy), _node, Ct)).Occurrence;
        occurrence.State.Should().Be(RecurringOccurrenceState.Started);
        return occurrence;
    }

    private static async Task<long> DecidedAsync(BrowserHost host, OverlapPolicy policy) =>
        (await host.Store.CreateOccurrenceAsync(Occurrence(policy), _node, Ct)).Occurrence.Id;

    /// <summary>
    /// Claims the occurrence's job, jumps the clock by <paramref name="runFor"/> and ends the attempt, with the clock
    /// held throughout, so the attempt runs exactly <paramref name="runFor"/> and the page's duration text is fixed.
    /// </summary>
    private static async Task RunAsync(BrowserHost host, RecurringOccurrence occurrence, TimeSpan runFor, bool failed)
    {
        var id = occurrence.JobId!;
        host.Clock.Hold();
        try
        {
            var claim = (await host.Store.ClaimJobByIdAsync(id, _node, _lease, Ct)).Claimed!;
            host.Clock.Jump(runFor);
            var ended = failed
                ? await host.Store.MarkJobFailedAsync(
                    id, claim.LeaseToken, _node, new JobFailure("System.InvalidOperationException", "the report failed", "at Report.Run()"), null, JobTransitionReason.AttemptsExhausted, null, Ct)
                : await host.Store.MarkJobSucceededAsync(id, claim.LeaseToken, _node, null, null, Ct);
            ended.Should().NotBeNull();
        }
        finally
        {
            host.Clock.Release();
        }
    }
}
