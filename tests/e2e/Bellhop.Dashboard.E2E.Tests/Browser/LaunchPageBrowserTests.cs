using System.Collections.Concurrent;
using Bellhop.Dashboard.Endpoints;
using Bellhop.Dashboard.Launches;
using Bellhop.Jobs;
using Bellhop.Scheduling;
using Bellhop.Serialization;
using Bellhop.Storage;
using Bellhop.Tests.TestSupport;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Bellhop.Dashboard.Tests.Browser;

/// <summary>
/// The launch page in a browser: the form generated from the conformance record, the page's own checks and the
/// server's errors shown at their fields, each mode launching what the form holds with links to what it created, the
/// recent launches with who launched them, the blocked button without operate permission or on a read-only dashboard,
/// and a custom editor the host serves, or the generated form when its module cannot be loaded. The host is an open
/// Development dashboard, so its launches are the anonymous principal's; the browser's zone is Europe/Berlin.
/// </summary>
public sealed class LaunchPageBrowserTests(BrowserFixture browser)
{
    /// <summary>Where the host serves the report job's editor module.</summary>
    private const string _editorPath = "/editors/send-report.js";

    /// <summary>A module path the host serves nothing at.</summary>
    private const string _missingEditorPath = "/editors/missing.js";

    /// <summary>
    /// The report job's editor: an email input whose every change gives the page a whole payload, and marks on its
    /// element that say it was mounted and for which job type.
    /// </summary>
    private const string _editorModule =
        """
        export default function mount(element, context) {
          const label = document.createElement("label");
          label.htmlFor = "custom-email";
          label.textContent = "Send the report to";
          const input = document.createElement("input");
          input.id = "custom-email";
          input.disabled = context.disabled;
          input.value = context.value && typeof context.value.email === "string" ? context.value.email : "";
          input.addEventListener("input", () => context.setValue({ email: input.value, title: "From the editor", copies: 3 }));
          element.append(label, input);
          element.dataset.mounted = context.jobName;
          return () => { delete element.dataset.mounted; };
        }
        """;

    private static readonly BrowserNewContextOptions _berlin = new() { TimezoneId = "Europe/Berlin" };

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Req", "TECH-95")]
    public async Task TheConformanceRecordsForm_ShowsEachFieldWithItsLabelKindAndRequiredMark_AndACollectionGrowsAndShrinks()
    {
        await using var host = await StartAsync();
        await using var context = await browser.NewContextAsync(_berlin);
        var page = await OpenAsync(context, host, LaunchForm.StoredName);
        var form = page.GetByTestId("launch-form");

        foreach (var (path, kind, label) in new[]
        {
            ("", "object", "Payload"),
            ("title", "text", "Report title (required)"),
            ("day", "number", "day"),
            ("frequency", "choice", "frequency"),
            ("format", "choice", "format"),
            ("sendAt", "date-time", "sendAt"),
            ("cutOff", "local", "cutOff"),
            ("notBefore", "date-time", "notBefore"),
            ("copies", "number", "copies"),
            ("recipient", "object", "recipient"),
            ("recipient.email", "email", "Recipient email (required)"),
            ("recipient.name", "text", "name"),
            ("lines", "array", "lines"),
            ("extras", "json", "extras (JSON)"),
            ("apiToken", "password", "apiToken (required)"),
            ("notes", "textarea", "Notes"),
            ("channels", "array", "channels (required)"),
            ("link", "url", "link"),
            ("ratio", "number", "ratio"),
            ("until", "date", "until"),
            ("at", "time", "at"),
        })
        {
            var field = Field(form, path);
            await Expect(field).ToHaveAttributeAsync("data-kind", kind, DashboardPages.Attribute);
            await Expect(field.Locator(":scope > label, :scope > legend")).ToHaveTextAsync(label);
        }

        await Expect(Field(form, "title")).ToContainTextAsync("Shown on the cover.");
        await Expect(Field(form, "notes")).ToContainTextAsync("Kept with the report.");
        (await Field(form, "frequency").Locator("option").AllTextContentsAsync()).Should().Equal("Daily", "Weekly", "Monthly");
        (await Field(form, "format").Locator("option").AllTextContentsAsync()).Should().Equal("Pdf", "Csv");
        var sendAt = Field(form, "sendAt");
        await Expect(sendAt.Locator("input[type=date]")).ToHaveCountAsync(1);
        await Expect(sendAt.Locator("input[type=time]")).ToHaveCountAsync(1);
        await Expect(sendAt.Locator("select")).ToHaveValueAsync("Europe/Berlin", new LocatorAssertionsToHaveValueOptions { Timeout = DashboardPages.Timeout });
        await Expect(Field(form, "copies").Locator("input")).ToHaveValueAsync("");

        // A collection: two items added, a value in the second, then the first removed, so the second's value moves up.
        var lines = Field(form, "lines");
        await Expect(lines.GetByTestId("array-empty")).ToBeVisibleAsync();
        await lines.GetByTestId("array-add").ClickAsync();
        await lines.GetByTestId("array-add").ClickAsync();
        await Expect(lines.GetByTestId("array-item")).ToHaveCountAsync(2);
        await Expect(Field(form, "lines[1].label")).ToHaveAttributeAsync("data-kind", "text");
        await Expect(Field(form, "lines[1].label").Locator(":scope > label")).ToHaveTextAsync("label (required)");
        await Expect(Field(form, "lines[1].quantity")).ToHaveAttributeAsync("data-kind", "number");
        await Field(form, "lines[1].label").Locator("input").FillAsync("South");
        await lines.GetByTestId("array-item").First.GetByTestId("array-remove").ClickAsync();
        await Expect(lines.GetByTestId("array-item")).ToHaveCountAsync(1);
        await Expect(Field(form, "lines[1].label")).ToHaveCountAsync(0);
        await Expect(Field(form, "lines[0].label").Locator("input")).ToHaveValueAsync("South");
    }

    [Fact]
    [Trait("Req", "TECH-95")]
    [Trait("Req", "REQ-320")]
    [Trait("Req", "NFR-41")]
    public async Task TheConformanceRecordFilledIn_LaunchesWithRunNow_HoldingEveryValueEntered_AndItsSensitiveValueReachesNoResponseLogOrBrowserStore()
    {
        var host = await StartAsync();
        try
        {
            await using var context = await browser.NewContextAsync(_berlin);
            var console = new ConcurrentQueue<string>();
            var page = await OpenAsync(context, host, LaunchForm.StoredName);
            page.Console += (_, message) => console.Enqueue(message.Text);
            var form = page.GetByTestId("launch-form");

            await Field(form, "title").Locator("input").FillAsync("Monthly sales");
            await Field(form, "day").Locator("input").FillAsync("12");
            await Field(form, "frequency").Locator("select").SelectOptionAsync(new SelectOptionValue { Label = "Monthly" });
            await Field(form, "format").Locator("select").SelectOptionAsync(new SelectOptionValue { Label = "Csv" });
            await Field(form, "sendAt").Locator("input[type=date]").FillAsync("2026-12-24");
            await Field(form, "sendAt").Locator("input[type=time]").FillAsync("09:00");
            await Field(form, "sendAt").Locator("select").SelectOptionAsync("Europe/Berlin");
            await Field(form, "cutOff").Locator("input").FillAsync("2026-12-23T18:30");
            await Field(form, "recipient.email").Locator("input").FillAsync("olga@example.com");
            await Field(form, "recipient.name").Locator("input").FillAsync("Olga");
            await Field(form, "lines").GetByTestId("array-add").ClickAsync();
            await Field(form, "lines[0].label").Locator("input").FillAsync("North");
            await Field(form, "lines[0].quantity").Locator("input").FillAsync("3");
            await Field(form, "extras").Locator("textarea").FillAsync("""{"east":{"label":"East","quantity":1}}""");
            await Field(form, "apiToken").Locator("input").FillAsync(SecretScan.CanaryPassword);
            await Field(form, "notes").Locator("textarea").FillAsync("First line\nSecond line");
            await Field(form, "channels").GetByTestId("array-add").ClickAsync();
            await Field(form, "channels[0]").Locator("input").FillAsync("email");
            await Field(form, "link").Locator("input").FillAsync("https://reports.example/sales");
            await Field(form, "ratio").Locator("input").FillAsync("2.5");
            await Field(form, "until").Locator("input").FillAsync("2027-01-31");
            await Field(form, "at").Locator("input").FillAsync("09:00");
            await page.GetByTestId("launch-submit").ClickAsync();

            var job = await LaunchedJobAsync(page, "now");
            var stored = (await host.Store.GetJobAsync(job, Ct))!;
            stored.State.Should().Be(JobState.Enqueued);
            Read<LaunchForm>(stored.Payload).Should().BeEquivalentTo(
                new LaunchForm(
                    "Monthly sales",
                    12,
                    ReportFrequency.Monthly,
                    ReportFormat.Csv,
                    new DateTimeOffset(2026, 12, 24, 9, 0, 0, TimeSpan.FromHours(1)),
                    new DateTime(2026, 12, 23, 18, 30, 0),
                    NotBefore: null,
                    Copies: null,
                    new ReportRecipient("olga@example.com", "Olga"),
                    [new ReportLine { Label = "North", Quantity = 3 }],
                    new Dictionary<string, ReportLine> { ["east"] = new() { Label = "East", Quantity = 1 } },
                    SecretScan.CanaryPassword)
                {
                    Notes = "First line\nSecond line",
                    Channels = ["email"],
                    Link = "https://reports.example/sales",
                    Ratio = 2.5,
                    Until = new DateTime(2027, 1, 31),
                    At = "09:00:00",
                },
                "the job holds every value entered, the nullable fields left empty as null");
            stored.Parameters[JobParameters.LaunchedByKey].Should().Be("\"anonymous\"");

            // The job's own page, which the result links to, reads the job back: masked, as every response is scanned.
            await page.GetByTestId("launch-result").GetByRole(AriaRole.Link).ClickAsync();
            await Expect(page.GetByTestId("job-detail")).ToBeVisibleAsync(DashboardPages.Visible);
            page.Url.Should().NotContain(SecretScan.CanaryPassword);
            var stores = await page.EvaluateAsync<string>("() => JSON.stringify([Object.entries(localStorage), Object.entries(sessionStorage)])");
            stores.Should().NotContain(SecretScan.CanaryPassword, "the form's values are kept in the page's state only");
            console.Should().NotContain(m => m.Contains(SecretScan.CanaryPassword, StringComparison.Ordinal));
        }
        finally
        {
            await host.DisposeAsync();
        }

        host.Findings.Should().BeEmpty("no response the host sent and nothing it logged holds the [Sensitive] value");
    }

    [Fact]
    [Trait("Req", "TECH-95")]
    [Trait("Req", "REQ-320")]
    public async Task ADateTimeFieldAtATimeTheZoneSkips_IsLaunchedAsTheGapsEnd_AsScheduleForReadsIt()
    {
        var host = await StartAsync(register: b => b.AddJob<ZonedReport, NoopHandler<ZonedReport>>());
        try
        {
            await using var context = await browser.NewContextAsync(_berlin);
            var page = await OpenAsync(context, host, ZonedReport.Name);
            var form = page.GetByTestId("launch-form");

            // Berlin's clocks go from 02:00 to 03:00 on 28 March 2027, so 02:30 does not happen there.
            await Field(form, "at").Locator("input[type=date]").FillAsync("2027-03-28");
            await Field(form, "at").Locator("input[type=time]").FillAsync("02:30");
            await Field(form, "at").Locator("select").SelectOptionAsync("Europe/Berlin");
            await page.GetByTestId("launch-submit").ClickAsync();

            var job = await LaunchedJobAsync(page, "now");
            var stored = (await host.Store.GetJobAsync(job, Ct))!;
            Read<ZonedReport>(stored.Payload).At.Should().Be(
                new DateTimeOffset(2027, 3, 28, 1, 0, 0, TimeSpan.Zero), "a skipped time is the gap's end, 03:00 in Berlin, as Schedule for reads it");
        }
        finally
        {
            await host.DisposeAsync();
        }
    }

    [Fact]
    [Trait("Req", "REQ-320")]
    [Trait("Req", "REQ-321")]
    [Trait("Req", "REQ-322")]
    [Trait("Req", "REQ-323")]
    [Trait("Req", "REQ-300")]
    public async Task EachMode_LaunchesFromThePage_LinksToWhatItCreated_AndTheRecentLaunchesShowWhoLaunched()
    {
        await using var host = await StartAsync();

        // A user's launch made elsewhere, so the list shows a name besides this session's.
        var welcome = (await host.Store.CreateJobAsync(new NewJob("send-welcome-email", "{\"Email\":\"x@example.com\"}", "default"), "elsewhere", Ct)).JobId;
        await host.Store.RecordLaunchAsync(
            new NewLaunch { Kind = LaunchKind.RunNow, JobName = "send-welcome-email", JobId = welcome, LaunchedBy = "olga", LaunchedAt = host.Clock.GetUtcNow() },
            keep: 1000,
            Ct);
        await using var context = await browser.NewContextAsync(_berlin);
        var page = await OpenAsync(context, host, SendReport.Name);
        var rows = page.GetByTestId("launches-table").Locator("tbody tr");
        await Expect(rows).ToHaveCountAsync(1, new LocatorAssertionsToHaveCountOptions { Timeout = DashboardPages.Timeout });
        await Expect(rows.First.GetByTestId("launched-by")).ToHaveTextAsync("olga");
        await FillReportAsync(page, "ana@example.com", "Weekly sales", "2");

        await page.GetByTestId("launch-submit").ClickAsync();
        var now = await LaunchedJobAsync(page, "now");
        await Expect(rows).ToHaveCountAsync(2, new LocatorAssertionsToHaveCountOptions { Timeout = DashboardPages.Timeout });

        await page.GetByTestId("launch-mode-schedule").CheckAsync();
        await page.Locator("#launch-schedule-date").FillAsync("2030-01-15");
        await page.Locator("#launch-schedule-time").FillAsync("09:00");
        await page.Locator("#launch-schedule-zone").SelectOptionAsync("Europe/Berlin");
        await page.GetByTestId("launch-submit").ClickAsync();
        var scheduled = await LaunchedJobAsync(page, "schedule");
        await Expect(rows).ToHaveCountAsync(3, new LocatorAssertionsToHaveCountOptions { Timeout = DashboardPages.Timeout });

        await page.GetByTestId("launch-mode-recurring").CheckAsync();
        await page.Locator("#launch-recurring-name").FillAsync("weekly-report");
        await page.Locator("#launch-recurring-schedule").FillAsync("0 9 * * 1");
        await page.Locator("#launch-recurring-mode").SelectOptionAsync("local");
        await page.Locator("#launch-recurring-zone").SelectOptionAsync("Europe/Berlin");
        await page.GetByTestId("launch-submit").ClickAsync();
        var result = page.GetByTestId("action-result").GetByTestId("launch-result");
        await Expect(result).ToHaveAttributeAsync("data-launch-kind", "recurring", DashboardPages.Attribute);
        await Expect(result.GetByRole(AriaRole.Link)).ToHaveAttributeAsync("href", "#/recurring");
        await Expect(rows).ToHaveCountAsync(4, new LocatorAssertionsToHaveCountOptions { Timeout = DashboardPages.Timeout });

        var stored = new[] { (await host.Store.GetJobAsync(now, Ct))!, (await host.Store.GetJobAsync(scheduled, Ct))! };
        stored.Select(j => (j.State, j.ScheduledAt, j.Parameters[JobParameters.LaunchedByKey])).Should().Equal(
            (JobState.Enqueued, (DateTimeOffset?)null, "\"anonymous\""),
            (JobState.Scheduled, new DateTimeOffset(2030, 1, 15, 8, 0, 0, TimeSpan.Zero), "\"anonymous\""));
        stored.Select(j => Read<SendReport>(j.Payload)).Should().AllBeEquivalentTo(new SendReport("ana@example.com", "Weekly sales", 2));
        var recurring = (await host.Store.GetRecurringJobsAsync(Ct)).Should().ContainSingle().Subject;
        (recurring.Name, recurring.Schedule, recurring.TimeMode, recurring.TimeZone, recurring.Origin)
            .Should().Be(("weekly-report", "0 9 * * 1", TimeMode.Local, "Europe/Berlin", RecurringJobOrigin.Runtime));

        (await rows.EvaluateAllAsync<string[]>("rows => rows.map(r => r.dataset.launchKind)")).Should().Equal("recurring", "schedule", "now", "now");
        (await rows.GetByTestId("launched-by").AllTextContentsAsync()).Should().Equal("anonymous", "anonymous", "anonymous", "olga");
        await Expect(rows.Nth(0).GetByTestId("launch-created")).ToContainTextAsync("weekly-report");
        await Expect(rows.Nth(1).GetByTestId("launch-created").GetByRole(AriaRole.Link)).ToHaveAttributeAsync("href", $"#/jobs/{scheduled.Value}");
        await Expect(rows.Nth(2).GetByTestId("launch-created").GetByRole(AriaRole.Link)).ToHaveAttributeAsync("href", $"#/jobs/{now.Value}");
        await Expect(rows.Nth(3).Locator("time")).ToHaveAttributeAsync("datetime", new System.Text.RegularExpressions.Regex("^\\d{4}-\\d{2}-\\d{2}T"));
    }

    [Fact]
    [Trait("Req", "REQ-319")]
    [Trait("Req", "SCN-305")]
    public async Task ThePagesOwnChecks_AndTheServersErrors_AreShownAtTheirFields_AndNothingIsLaunched()
    {
        await using var host = await StartAsync();
        await using var context = await browser.NewContextAsync(_berlin);
        var page = await OpenAsync(context, host, SendReport.Name);
        var posts = 0;
        page.Request += (_, request) =>
        {
            if (request.Method == "POST" && request.Url.EndsWith("/api/launch", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref posts);
            }
        };
        var form = page.GetByTestId("launch-form");

        // The page's own checks: the email left empty, a title too short, copies past the range; nothing is sent.
        await FillReportAsync(page, "", "ab", "11");
        await page.GetByTestId("launch-submit").ClickAsync();

        var summary = page.GetByTestId("launch-errors");
        await Expect(summary).ToBeVisibleAsync(DashboardPages.Visible);
        (await summary.Locator("li[data-error-path]").EvaluateAllAsync<string[]>("items => items.map(i => i.dataset.errorPath)"))
            .Should().BeEquivalentTo("email", "title", "copies");
        foreach (var path in new[] { "email", "title", "copies" })
        {
            await Expect(Field(form, path).GetByTestId("field-error")).ToBeVisibleAsync();
            await Expect(Field(form, path).Locator("input")).ToHaveAttributeAsync("aria-invalid", "true");
        }

        await Expect(page.GetByTestId("launch-errors")).ToBeFocusedAsync();
        Volatile.Read(ref posts).Should().Be(0, "the page refuses the form before sending it");

        // The server's rules: an email that is not one, which only the server checks.
        await FillReportAsync(page, "not-an-email", "Weekly sales", "2");
        await page.GetByTestId("launch-submit").ClickAsync();

        await Expect(page.GetByTestId("action-error")).ToHaveTextAsync(DashboardLaunches.PayloadInvalid, new LocatorAssertionsToHaveTextOptions { Timeout = DashboardPages.Timeout });
        await Expect(summary.Locator("li[data-error-path]")).ToHaveCountAsync(1);
        await Expect(summary.Locator("li[data-error-path='email']")).ToBeVisibleAsync();
        await Expect(Field(form, "email").GetByTestId("field-error")).ToBeVisibleAsync();
        await Expect(Field(form, "title").GetByTestId("field-error")).ToHaveCountAsync(0);
        Volatile.Read(ref posts).Should().Be(1, "the server decided");

        // A mode's own fields: Schedule for without a date.
        await FillReportAsync(page, "ana@example.com", "Weekly sales", "2");
        await page.GetByTestId("launch-mode-schedule").CheckAsync();
        await page.Locator("#launch-schedule-time").FillAsync("09:00");
        await page.GetByTestId("launch-submit").ClickAsync();
        await Expect(page.GetByTestId("launch-schedule").GetByTestId("field-error")).ToHaveTextAsync("Give the date to run the job on.");
        await Expect(page.Locator("#launch-schedule-date")).ToHaveAttributeAsync("aria-invalid", "true");
        Volatile.Read(ref posts).Should().Be(1);

        (await host.Store.QueryJobsAsync(new JobQuery(), new JobIndexPage(10), Ct)).Should().BeEmpty();
        (await host.Store.GetLaunchesAsync(10, Ct)).Should().BeEmpty();
        await Expect(page.GetByTestId("launches-empty")).ToBeVisibleAsync();
    }

    public static TheoryData<string> WithoutOperate => ["a viewer", "a read-only dashboard"];

    [Theory]
    [MemberData(nameof(WithoutOperate))]
    [Trait("Req", "INV-301")]
    [Trait("Req", "INV-302")]
    [Trait("Req", "SCN-303")]
    [Trait("Req", "SCN-304")]
    public async Task WithoutOperate_ThePageSaysWhy_AndItsLaunchButtonIsMarkedDisabled_ButKeepsFocus_AndLaunchesNothing(string without)
    {
        var readOnly = without == "a read-only dashboard";
        await using var host = await StartAsync(readOnly ? d => d.ReadOnly() : null);
        await using var context = await browser.NewContextAsync(_berlin);
        if (!readOnly)
        {
            // The open Development host gives every request operate, so the session's access is answered as a viewer's;
            // the server's 403 for a viewer is proven over HTTP.
            await context.RouteAsync("**/api/access", route => route.FulfillAsync(new RouteFulfillOptions
            {
                Status = 200,
                ContentType = "application/json",
                Body = "{\"principal\":\"vic\",\"authenticated\":true,\"permission\":\"view\",\"readOnly\":false,\"apiKeys\":false,\"byApiKey\":false}",
            }));
        }

        var page = await OpenAsync(context, host, SendReport.Name);
        var posts = 0;
        page.Request += (_, request) =>
        {
            if (request.Method == "POST")
            {
                Interlocked.Increment(ref posts);
            }
        };

        await Expect(page.Locator("#launch-operate-note").GetByTestId("operate-note")).ToHaveTextAsync(
            readOnly ? "The dashboard is read-only, so it offers no actions." : "Actions need operate permission; this session has view permission.",
            new LocatorAssertionsToHaveTextOptions { Timeout = DashboardPages.Timeout });
        var submit = page.GetByTestId("launch-submit");
        await Expect(submit).ToHaveAttributeAsync("aria-disabled", "true", DashboardPages.Attribute);
        await Expect(submit).ToHaveAttributeAsync("aria-describedby", "launch-operate-note");
        (await submit.EvaluateAsync<bool>("b => b.hasAttribute('disabled')")).Should().BeFalse("a disabled button would drop focus; it is marked with aria-disabled");
        await Expect(Field(page.GetByTestId("launch-form"), "email")).ToBeVisibleAsync();

        await FillReportAsync(page, "ana@example.com", "Weekly sales", "2");
        await submit.FocusAsync();

        // Forced: Playwright counts an aria-disabled button as not enabled, and would wait for it to be.
        await submit.ClickAsync(new LocatorClickOptions { Force = true });
        await page.Keyboard.PressAsync("Enter");

        await Expect(submit).ToBeFocusedAsync();
        await Expect(page.GetByTestId("launch-result")).ToHaveCountAsync(0);
        Volatile.Read(ref posts).Should().Be(0, "nothing is sent");
        (await host.Store.QueryJobsAsync(new JobQuery(), new JobIndexPage(10), Ct)).Should().BeEmpty();
    }

    [Fact]
    [Trait("Req", "REQ-324")]
    public async Task ACustomEditorServedByTheHost_IsMountedInPlaceOfTheForm_AndItsValueIsLaunched_WhileOtherTypesKeepTheGeneratedForm()
    {
        await using var host = await StartAsync(d => d.AddLaunchEditor<SendReport>(_editorPath));
        await using var context = await browser.NewContextAsync(_berlin);
        var page = await OpenAsync(context, host, LaunchForm.StoredName);
        var form = page.GetByTestId("launch-form");
        await Expect(Field(form, "title")).ToBeVisibleAsync();
        await Expect(page.GetByTestId("launch-editor")).ToHaveCountAsync(0);

        await page.Locator("#launch-job-type").SelectOptionAsync(SendReport.Name);

        var editor = page.GetByTestId("launch-editor");
        await Expect(editor).ToHaveAttributeAsync("data-mounted", SendReport.Name, DashboardPages.Attribute);
        (await editor.GetAttributeAsync("data-editor")).Should().StartWith(_editorPath);
        await Expect(form.Locator("[data-field]")).ToHaveCountAsync(0);
        await page.GetByLabel("Send the report to").FillAsync("editor@example.com");
        await page.GetByTestId("launch-submit").ClickAsync();

        var job = await LaunchedJobAsync(page, "now");
        Read<SendReport>((await host.Store.GetJobAsync(job, Ct))!.Payload).Should().Be(new SendReport("editor@example.com", "From the editor", 3));
        await page.Locator("#launch-job-type").SelectOptionAsync(LaunchForm.StoredName);
        await Expect(Field(form, "title")).ToBeVisibleAsync();
        await Expect(page.GetByTestId("launch-editor")).ToHaveCountAsync(0);
    }

    [Fact]
    [Trait("Req", "REQ-324")]
    public async Task AnEditorWhoseModuleCannotBeLoaded_IsReported_AndTheGeneratedFormIsShown_AndLaunches()
    {
        await using var host = await StartAsync(d => d.AddLaunchEditor<SendReport>(_missingEditorPath));
        await using var context = await browser.NewContextAsync(_berlin);
        var page = await OpenAsync(context, host, SendReport.Name);

        await Expect(page.GetByTestId("editor-error")).ToBeVisibleAsync(DashboardPages.Visible);
        await Expect(page.GetByTestId("launch-editor")).ToHaveCountAsync(0);
        await FillReportAsync(page, "ana@example.com", "Weekly sales", "2");
        await page.GetByTestId("launch-submit").ClickAsync();

        var job = await LaunchedJobAsync(page, "now");
        Read<SendReport>((await host.Store.GetJobAsync(job, Ct))!.Payload).Should().Be(new SendReport("ana@example.com", "Weekly sales", 2));
    }

    // ---- Helpers ----

    /// <summary>
    /// An open Development host with the conformance record and the report job registered besides the welcome job, a
    /// serializer writing camel case, and the editor module served at <see cref="_editorPath"/>; with what
    /// <paramref name="register"/> adds to Bellhop.
    /// </summary>
    private static Task<BrowserHost> StartAsync(Action<BellhopDashboardConventionBuilder>? dashboard = null, Action<BellhopBuilder>? register = null) =>
        BrowserHost.StartAsync(
            front: app => app.Use(async (context, next) =>
            {
                if (context.Request.Path == _editorPath)
                {
                    context.Response.ContentType = "text/javascript; charset=utf-8";
                    await context.Response.WriteAsync(_editorModule, context.RequestAborted);
                    return;
                }

                await next(context);
            }),
            dashboard: dashboard,
            bellhop: b =>
            {
                b.Services.AddSingleton<IJobSerializer>(LaunchMetadata.Serializer(LaunchMetadata.Reflection));
                b.AddJob<LaunchForm, NoopHandler<LaunchForm>>().AddJob<SendReport, NoopHandler<SendReport>>();
                register?.Invoke(b);
            });

    /// <summary>Opens the launch page with <paramref name="jobType"/> chosen, once its job types have arrived.</summary>
    private static async Task<IPage> OpenAsync(IBrowserContext context, BrowserHost host, string jobType)
    {
        var page = await context.NewPageAsync();
        await page.GotoAsync(new Uri(host.DashboardUrl, "#/launch").ToString());
        await Expect(DashboardPages.Launch(page)).ToHaveAttributeAsync("data-loaded", "true", DashboardPages.Attribute);
        await page.Locator("#launch-job-type").SelectOptionAsync(jobType);
        await Expect(page.Locator("#launch-job-type")).ToHaveValueAsync(jobType);
        return page;
    }

    private static ILocator Field(ILocator form, string path) => form.Locator($"[data-field='{path}']");

    private static async Task FillReportAsync(IPage page, string email, string title, string copies)
    {
        var form = page.GetByTestId("launch-form");
        await Field(form, "email").Locator("input").FillAsync(email);
        await Field(form, "title").Locator("input").FillAsync(title);
        await Field(form, "copies").Locator("input").FillAsync(copies);
    }

    /// <summary>The job a launch of <paramref name="kind"/> created, read from the link its success message gives.</summary>
    private static async Task<JobId> LaunchedJobAsync(IPage page, string kind)
    {
        var result = page.GetByTestId("action-result").GetByTestId("launch-result");
        await Expect(result).ToHaveAttributeAsync("data-launch-kind", kind, DashboardPages.Attribute);
        var link = result.GetByRole(AriaRole.Link);
        await Expect(link).ToHaveAttributeAsync("href", new System.Text.RegularExpressions.Regex("^#/jobs/"));
        var href = (await link.GetAttributeAsync("href"))!;
        return new JobId(Uri.UnescapeDataString(href["#/jobs/".Length..]));
    }

    private static T Read<T>(string json) => (T)LaunchMetadata.Serializer(LaunchMetadata.Reflection).Deserialize(json, typeof(T))!;
}
