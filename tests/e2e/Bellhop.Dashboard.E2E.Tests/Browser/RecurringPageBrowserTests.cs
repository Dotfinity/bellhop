using Bellhop.Jobs;
using Bellhop.Scheduling;
using Bellhop.Storage;
using Bellhop.Tests.TestSupport;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Bellhop.Dashboard.Tests.Browser;

/// <summary>
/// The recurring page in a browser: each job's schedule with its time zone, its next runs in that zone and its last
/// outcome, and the trigger, pause, resume and edit actions made from the page, with the server's refusals shown.
/// </summary>
public sealed class RecurringPageBrowserTests(BrowserFixture browser)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "REQ-310")]
    [Trait("Req", "REQ-230")]
    [Trait("Req", "REQ-228")]
    [Trait("Req", "REQ-231")]
    public async Task EachJob_ShowsItsScheduleInItsZone_ItsNextRunsInThatZone_AndItsLastOutcome()
    {
        await using var host = await BrowserHost.StartAsync();

        // Europe/Berlin moves 02:00 to 03:00 on 2026-03-29.
        (await host.Store.AddRecurringJobAsync(
            OperateApiChecks.Runtime("berlin-spring", "30 2 * * *", OperateApiChecks.At(2026, 3, 28, 1, 30)) with { TimeMode = TimeMode.Local, TimeZone = "Europe/Berlin" },
            Ct)).Should().BeTrue();
        await host.Recurring.AddAsync("hourly", "0 * * * *", new SendWelcomeEmail("hourly@example.com"), ct: Ct);
        var occurrence = await host.Store.CreateOccurrenceAsync(
            new NewOccurrence("hourly", new NewJob(OperateApiChecks.WelcomeJob, "{\"Email\":\"o@example.com\"}", "default", maxAttempts: 1), OverlapPolicy.Skip), "node-a", Ct);
        var run = (await host.Store.ClaimJobByIdAsync(occurrence.Job!.Id, "node-a", TimeSpan.FromMinutes(1), Ct)).Claimed!;
        (await host.Store.EndRunAsync(run.Job.Id, run.LeaseToken, "node-a", RunOutcome.Succeeded(), Ct)).Should().NotBeNull();
        await using var context = await browser.NewContextAsync();
        var page = await context.NewPageAsync();

        await page.GotoAsync(RecurringUrl(host));

        var berlin = Item(page, "berlin-spring");
        await Expect(berlin).ToBeVisibleAsync(DashboardPages.Visible);
        (await NextRunsAsync(berlin)).Should().Equal(
            ["2026-03-28T02:30:00+01:00", "2026-03-29T03:00:00+02:00", "2026-03-30T02:30:00+02:00", "2026-03-31T02:30:00+02:00", "2026-04-01T02:30:00+02:00"],
            "the skipped 02:30 runs once at the end of the gap, in summer time");
        (await berlin.GetByTestId("next-runs").Locator("li").First.InnerTextAsync()).Should().Be("2026-03-28 02:30 +01:00 (Europe/Berlin)");
        (await berlin.GetByTestId("time-zone").InnerTextAsync()).Should().Be("Europe/Berlin", "the time zone is shown next to the schedule");
        (await berlin.GetByTestId("schedule").InnerTextAsync()).Should().Be("30 2 * * *");
        await Expect(berlin.GetByTestId("last-outcome-none")).ToBeVisibleAsync();

        var hourly = Item(page, "hourly");
        (await hourly.GetByTestId("time-zone").InnerTextAsync()).Should().Be("UTC");
        (await NextRunsAsync(hourly)).Select(run => DateTimeOffset.Parse(run, System.Globalization.CultureInfo.InvariantCulture)).Should().Equal(
            await host.Recurring.GetNextOccurrencesAsync("hourly", 5, Ct), "the page shows the manager's next runs");
        (await NextRunsAsync(hourly)).Should().AllSatisfy(run => run.Should().EndWith("+00:00"), "a UTC job's runs are in UTC");
        await Expect(hourly.GetByTestId("last-outcome")).ToHaveAttributeAsync("data-outcome", "succeeded");
        await Expect(hourly.GetByTestId("last-outcome").Locator("a")).ToHaveAttributeAsync("href", "#/jobs/" + run.Job.Id.Value);
    }

    [Fact]
    [Trait("Req", "REQ-310")]
    [Trait("Req", "REQ-226")]
    public async Task TriggerNow_CreatesAnOccurrenceAtOnce_SaysWhichJobStarted_AndLeavesTheNextRunsAsTheyWere()
    {
        await using var host = await BrowserHost.StartAsync();
        var name = (await host.ExamplesAsync()).Recurring;
        var nextRunAt = (await StoredAsync(host, name))!.NextRunAt;
        await using var context = await browser.NewContextAsync();
        var page = await context.NewPageAsync();
        await page.GotoAsync(RecurringUrl(host));
        var item = Item(page, name);
        await Expect(item.GetByTestId("next-runs")).ToBeVisibleAsync(DashboardPages.Visible);
        var before = await NextRunsAsync(item);

        await item.GetByRole(AriaRole.Button, new LocatorGetByRoleOptions { Name = "Trigger now " + name }).ClickAsync();

        await Expect(item.GetByTestId("action-result")).ToContainTextAsync("started as job", new LocatorAssertionsToContainTextOptions { Timeout = DashboardPages.Timeout });
        var started = host.Store.ListJobs().Should().ContainSingle(j => j.Name == OperateApiChecks.WelcomeJob).Subject;
        await Expect(item.GetByTestId("action-result").Locator("a")).ToHaveAttributeAsync("href", "#/jobs/" + started.Id.Value);
        (await StoredAsync(host, name))!.NextRunAt.Should().Be(nextRunAt, "a trigger leaves nextRunAt as it was");
        (await NextRunsAsync(item)).Should().Equal(before);
    }

    [Fact]
    [Trait("Req", "REQ-310")]
    [Trait("Req", "REQ-214")]
    [Trait("Req", "REQ-215")]
    public async Task Pause_AsksToConfirm_ThenMarksTheJobPaused_AndResume_MarksItActiveAgain()
    {
        await using var host = await BrowserHost.StartAsync();
        var name = (await host.ExamplesAsync()).Recurring;
        await using var context = await browser.NewContextAsync();
        var page = await context.NewPageAsync();
        await page.GotoAsync(RecurringUrl(host));
        var item = Item(page, name);
        await Expect(item).ToHaveAttributeAsync("data-recurring-state", "active", DashboardPages.Attribute);

        await item.GetByRole(AriaRole.Button, new LocatorGetByRoleOptions { Name = "Pause " + name }).ClickAsync();
        await Expect(item.GetByTestId("confirm")).ToBeVisibleAsync();
        (await StoredAsync(host, name))!.State.Should().Be(RecurringJobState.Active, "nothing changes before it is confirmed");
        await item.GetByTestId("confirm").GetByRole(AriaRole.Button, new LocatorGetByRoleOptions { Name = "Confirm pause of " + name }).ClickAsync();

        await Expect(item).ToHaveAttributeAsync("data-recurring-state", "paused", DashboardPages.Attribute);
        await Expect(item.GetByTestId("action-result")).ToHaveTextAsync("Paused.");
        (await StoredAsync(host, name))!.State.Should().Be(RecurringJobState.Paused);

        await item.GetByRole(AriaRole.Button, new LocatorGetByRoleOptions { Name = "Resume " + name }).ClickAsync();

        await Expect(item).ToHaveAttributeAsync("data-recurring-state", "active", DashboardPages.Attribute);
        await Expect(item.GetByTestId("action-result")).ToHaveTextAsync("Resumed.");
        (await StoredAsync(host, name))!.State.Should().Be(RecurringJobState.Active);
    }

    [Fact]
    [Trait("Req", "REQ-310")]
    [Trait("Req", "REQ-212")]
    [Trait("Req", "REQ-209")]
    public async Task AnEdit_WithAnInvalidSchedule_ShowsWhatIsWrong_AndStoresNothing_ThenAValidOneIsSavedAndShown()
    {
        await using var host = await BrowserHost.StartAsync();
        await host.Recurring.AddAsync("runtime-edit", "0 * * * *", new SendWelcomeEmail("keep@example.com"), ct: Ct);
        var stored = (await StoredAsync(host, "runtime-edit"))!;
        await using var context = await browser.NewContextAsync();
        var page = await context.NewPageAsync();
        await page.GotoAsync(RecurringUrl(host));
        var item = Item(page, "runtime-edit");
        await item.GetByRole(AriaRole.Button, new LocatorGetByRoleOptions { Name = "Edit runtime-edit" }).ClickAsync();
        var form = item.GetByTestId("edit-form");

        await form.GetByLabel("Schedule").FillAsync("0 3 * *");
        await form.GetByRole(AriaRole.Button, new LocatorGetByRoleOptions { Name = "Save the schedule of runtime-edit" }).ClickAsync();

        await Expect(item.GetByTestId("action-error")).ToContainTextAsync("4 fields", new LocatorAssertionsToContainTextOptions { Timeout = DashboardPages.Timeout });
        (await StoredAsync(host, "runtime-edit")).Should().BeEquivalentTo(stored, "a refused edit stores nothing");

        await form.GetByLabel("Time mode").SelectOptionAsync("local");
        await form.GetByLabel("Time zone").FillAsync("Mars/Olympus_Mons");
        await form.GetByLabel("Schedule").FillAsync("30 2 * * *");
        await form.GetByRole(AriaRole.Button, new LocatorGetByRoleOptions { Name = "Save the schedule of runtime-edit" }).ClickAsync();

        await Expect(item.GetByTestId("action-error")).ToContainTextAsync("Mars/Olympus_Mons", new LocatorAssertionsToContainTextOptions { Timeout = DashboardPages.Timeout });
        (await StoredAsync(host, "runtime-edit")).Should().BeEquivalentTo(stored, "a refused edit stores nothing");

        await form.GetByLabel("Time zone").FillAsync("Asia/Tokyo");
        await form.GetByRole(AriaRole.Button, new LocatorGetByRoleOptions { Name = "Save the schedule of runtime-edit" }).ClickAsync();

        await Expect(item.GetByTestId("action-result")).ToHaveTextAsync("Saved.", new LocatorAssertionsToHaveTextOptions { Timeout = DashboardPages.Timeout });
        await Expect(item.GetByTestId("edit-form")).ToHaveCountAsync(0);
        await Expect(item.GetByTestId("schedule")).ToHaveTextAsync("30 2 * * *", new LocatorAssertionsToHaveTextOptions { Timeout = DashboardPages.Timeout });
        await Expect(item.GetByTestId("time-zone")).ToHaveTextAsync("Asia/Tokyo");
        var edited = (await StoredAsync(host, "runtime-edit"))!;
        (edited.Schedule, edited.TimeMode, edited.TimeZone, edited.Payload).Should().Be(("30 2 * * *", TimeMode.Local, "Asia/Tokyo", stored.Payload), "the edit changes the schedule and zone only");
        (await NextRunsAsync(item)).Should().AllSatisfy(run => run.Should().EndWith("T02:30:00+09:00"), "the next runs follow the new schedule in its zone");
    }

    [Fact]
    [Trait("Req", "REQ-310")]
    [Trait("Req", "REQ-211")]
    public async Task AnEditOfAJobDefinedInCode_IsRefusedSayingSo_OnThePage_AndStoresNothing()
    {
        await using var host = await BrowserHost.StartAsync();
        (await host.Store.AddRecurringJobAsync(OperateApiChecks.Code("code-fixed", "0 3 * * *", OperateApiChecks.At(2026, 12, 1, 3)), Ct)).Should().BeTrue();
        var stored = (await StoredAsync(host, "code-fixed"))!;
        await using var context = await browser.NewContextAsync();
        var page = await context.NewPageAsync();
        await page.GotoAsync(RecurringUrl(host));
        var item = Item(page, "code-fixed");
        await item.GetByRole(AriaRole.Button, new LocatorGetByRoleOptions { Name = "Edit code-fixed" }).ClickAsync();
        await Expect(item.GetByTestId("not-editable")).ToContainTextAsync("defined in code");

        await item.GetByTestId("edit-form").GetByLabel("Schedule").FillAsync("0 4 * * *");
        await item.GetByRole(AriaRole.Button, new LocatorGetByRoleOptions { Name = "Save the schedule of code-fixed" }).ClickAsync();

        await Expect(item.GetByTestId("action-error")).ToContainTextAsync("is defined in code", new LocatorAssertionsToContainTextOptions { Timeout = DashboardPages.Timeout });
        await Expect(item.GetByTestId("edit-form")).ToBeVisibleAsync();
        (await StoredAsync(host, "code-fixed")).Should().BeEquivalentTo(stored, "a refused edit stores nothing");
    }

    [Fact]
    [Trait("Req", "REQ-310")]
    public async Task AnActionOnAJobRemovedMeanwhile_ShowsThatNoneIsStored_AfterTheJobLeavesThePage()
    {
        await using var host = await BrowserHost.StartAsync();
        var name = (await host.ExamplesAsync()).Recurring;
        await using var context = await browser.NewContextAsync();
        var page = await context.NewPageAsync();
        await page.GotoAsync(RecurringUrl(host));
        var item = Item(page, name);
        await Expect(item).ToBeVisibleAsync(DashboardPages.Visible);
        (await host.Recurring.RemoveAsync(name, Ct)).Should().BeTrue();

        await item.GetByRole(AriaRole.Button, new LocatorGetByRoleOptions { Name = "Trigger now " + name }).ClickAsync();

        await Expect(page.GetByTestId("recurring-empty")).ToBeVisibleAsync(DashboardPages.Visible);
        await Expect(page.GetByTestId("left-error")).ToHaveTextAsync(
            OperateApiChecks.UnknownRecurringJob + " " + name + " is no longer stored.", new LocatorAssertionsToHaveTextOptions { Timeout = DashboardPages.Timeout });
        (await page.EvaluateAsync<bool>("document.activeElement.contains(document.querySelector('[data-testid=left-error]'))")).Should().BeTrue("focus, lost with the job, moves to the result");
        host.Store.ListJobs().Should().NotContain(j => j.Name == OperateApiChecks.WelcomeJob, "nothing was triggered");
        (await StoredAsync(host, name)).Should().BeNull("nothing was added back");
    }

    [Fact]
    [Trait("Req", "REQ-310")]
    [Trait("Req", "INV-302")]
    public async Task OnAReadOnlyDashboard_ThePageOffersNoAction_AndSaysWhy()
    {
        await using var host = await BrowserHost.StartAsync(dashboard: d => d.ReadOnly());
        var name = (await host.ExamplesAsync()).Recurring;
        await using var context = await browser.NewContextAsync();
        var page = await context.NewPageAsync();

        await page.GotoAsync(RecurringUrl(host));

        await Expect(page.GetByTestId("operate-note")).ToHaveTextAsync("The dashboard is read-only, so it offers no actions.", new LocatorAssertionsToHaveTextOptions { Timeout = DashboardPages.Timeout });
        await Expect(Item(page, name).GetByTestId("next-runs")).ToBeVisibleAsync(DashboardPages.Visible);
        await Expect(Item(page, name).GetByRole(AriaRole.Button)).ToHaveCountAsync(0);
    }

    /// <summary>The job as stored, or null when none is stored by that name.</summary>
    private static async Task<RecurringJobRecord?> StoredAsync(BrowserHost host, string name) =>
        (await host.Store.GetRecurringJobsAsync(Ct)).SingleOrDefault(j => j.Name == name);

    private static string RecurringUrl(BrowserHost host) => host.DashboardUrl + "#/recurring";

    private static ILocator Item(IPage page, string name) => page.Locator($"[data-recurring='{name}']");

    private static async Task<List<string>> NextRunsAsync(ILocator item) =>
        [.. await item.GetByTestId("next-runs").Locator("time").EvaluateAllAsync<string[]>("times => times.map(t => t.dateTime)")];
}
