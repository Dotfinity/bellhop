using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using Bellhop.Dashboard.Tests.Browser;
using Bellhop.Jobs;
using Deque.AxeCore.Commons;
using Deque.AxeCore.Playwright;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Bellhop.Acceptance.Tests;

/// <summary>
/// The dashboard during the run, on PostgreSQL, in the installed browser the dashboard's own browser tests drive: the
/// no-worker banner once the last worker has stopped, the pages the run fills, and automated passes over every page for
/// the three themes, the four widths and the keyboard. These passes are scripted checks run by the test, not the manual
/// pass of a person.
/// </summary>
public sealed partial class DashboardRunTests(DemoApps apps, BrowserFixture browser)
{
    private static readonly List<string> WcagTags = ["wcag2a", "wcag2aa", "wcag21a", "wcag21aa", "wcag22aa"];

    public static TheoryData<int> Widths => [360, 768, 1024, 1440];

    [Fact]
    [Trait("Req", "SCN-308")]
    [Trait("Req", "REQ-341")]
    [Trait("Req", "NFR-4")]
    public async Task OnceTheOnlyWorkerStoppedTenMinutesAgo_EveryPageShowsTheNoWorkerBanner_WithItsLastHeartbeat_AndTheEnqueuedJobsStayEnqueued()
    {
        await using var cluster = await AcceptanceCluster.StartAsync(apps, "dashboard-no-worker-banner");
        var worker = await cluster.StartNodeAsync(DemoApps.Worker, "worker-service");
        await worker.WaitForEventAsync(1004, "logs that its node runs");
        var api = await cluster.StartWebAsync(DemoApps.WebClientOnly, "web-api");
        api.Logs.Should().Contain(l => l.IsBellhop && l.EventId == 1004 && l.Message.Contains("worker no", StringComparison.Ordinal), "the web API registers the client and the dashboard, not the worker");
        (await worker.StopAsync()).Should().Be(0);
        var lastSeen = (await cluster.Rows.NodesAsync()).Should().ContainSingle(n => n.Node.Contains($":{worker.Id}:", StringComparison.Ordinal)).Subject.LastHeartbeatAt;

        using var client = cluster.AdminClient(api);
        for (var i = 0; i < 3; i++)
        {
            using var registered = await client.PostAsync(new Uri("acceptance/users", UriKind.Relative), content: null, AcceptanceRun.Ct);
            registered.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        await using var context = await cluster.NewBrowserContextAsync(browser);
        var dashboard = new Uri(api.BaseAddress, "jobs/");
        var overview = await DashboardBrowser.OpenAsync(context, dashboard.ToString());
        await Expect(DashboardBrowser.Banner(overview)).ToBeHiddenAsync();

        // Ten minutes later by the store's clock, which NodeLostAfter (5 minutes) is judged by.
        await cluster.Postgres.SetClockOffsetAsync(TimeSpan.FromMinutes(10));
        var welcome = (await cluster.Rows.JobsAsync()).First(j => j.Name == "send-welcome-email").Id;
        var detail = $"The last worker was seen at {lastSeen.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)} UTC.";
        foreach (var url in await DashboardBrowser.PagesAsync(context, dashboard, $"jobs/{welcome}"))
        {
            var page = await DashboardBrowser.OpenAsync(context, url);
            await Expect(DashboardBrowser.Banner(page)).ToBeVisibleAsync(DashboardBrowser.Visible);
            await Expect(DashboardBrowser.Banner(page)).ToContainTextAsync("No worker is running, so enqueued and scheduled jobs will not run.");
            await Expect(page.GetByTestId("no-worker-detail")).ToHaveTextAsync(detail);
            await page.ScreenshotAsync(new PageScreenshotOptions { Path = Path.Combine(cluster.Records, $"banner-{Slug(url)}.png"), FullPage = true });
            await page.CloseAsync();
        }

        await Expect(overview.Locator("[data-state=enqueued] [data-count]")).ToHaveAttributeAsync("data-count", "3", new LocatorAssertionsToHaveAttributeOptions { Timeout = DashboardBrowser.Timeout });
        (await cluster.Rows.JobsAsync()).Where(j => j.Name == "send-welcome-email").Should().HaveCount(3).And.OnlyContain(j => j.State == JobState.Enqueued, "no worker runs them");
        cluster.ShouldNotHaveLeakedSecrets();
    }

    [Fact]
    [Trait("Req", "NFR-1")]
    [Trait("Req", "NFR-4")]
    [Trait("Req", "REQ-308")]
    [Trait("Req", "REQ-310")]
    [Trait("Req", "REQ-311")]
    [Trait("Req", "REQ-313")]
    public async Task TheJobsRecurringDeadLettersAndQueuesPages_ShowTheRun()
    {
        await using var run = await DashboardRun.StartAsync(apps, "dashboard-pages");
        await using var context = await run.NewContextAsync(browser);

        var jobs = await DashboardBrowser.OpenAsync(context, run.Dashboard + "#/jobs");
        foreach (var job in await run.Cluster.Rows.JobsAsync())
        {
            await Expect(jobs.Locator($"tr[data-job-id='{job.Id}']")).ToBeVisibleAsync(DashboardBrowser.Visible);
        }

        var recurring = await DashboardBrowser.OpenAsync(context, run.Dashboard + "#/recurring");
        await Expect(recurring.Locator("[data-recurring='nightly-cleanup']")).ToBeVisibleAsync(DashboardBrowser.Visible);
        await Expect(recurring.Locator("[data-recurring='acceptance-tick']")).ToBeVisibleAsync(DashboardBrowser.Visible);
        await Expect(recurring.Locator("[data-recurring='nightly-cleanup']").GetByTestId("time-zone")).ToHaveTextAsync("Europe/Sofia");

        var deadLetters = await DashboardBrowser.OpenAsync(context, run.Dashboard + "#/dead-letters");
        await Expect(deadLetters.GetByTestId("dead-letters").Locator($"tr[data-job-id='{run.DeadLettered}']")).ToBeVisibleAsync(DashboardBrowser.Visible);

        var queues = await DashboardBrowser.OpenAsync(context, run.Dashboard + "#/queues");
        var waiting = queues.Locator($"tr[data-queue='{DashboardRun.WaitingQueue}']");
        await Expect(waiting).ToBeVisibleAsync(DashboardBrowser.Visible);
        await Expect(waiting.Locator("[data-depth]")).ToHaveAttributeAsync("data-depth", "1", new LocatorAssertionsToHaveAttributeOptions { Timeout = DashboardBrowser.Timeout });

        foreach (var (name, page) in new[] { ("jobs", jobs), ("recurring", recurring), ("dead-letters", deadLetters), ("queues", queues) })
        {
            await page.ScreenshotAsync(new PageScreenshotOptions { Path = Path.Combine(run.Cluster.Records, $"{name}.png"), FullPage = true });
        }

        run.Cluster.ShouldNotHaveLeakedSecrets();
    }

    [Fact]
    [Trait("Req", "NFR-48")]
    [Trait("Req", "NFR-50")]
    public async Task EveryPage_OffersTheLightDarkAndSystemThemes_SystemFollowsTheBrowser_AndAxeFindsNoViolationInAny()
    {
        await using var run = await DashboardRun.StartAsync(apps, "dashboard-themes");
        await using var context = await run.NewContextAsync(browser, new BrowserNewContextOptions { ColorScheme = ColorScheme.Light, ReducedMotion = ReducedMotion.Reduce });
        var scans = new List<string>();

        foreach (var url in await DashboardBrowser.PagesAsync(context, run.Dashboard, $"jobs/{run.Welcome}"))
        {
            var page = await DashboardBrowser.OpenAsync(context, url);
            var themes = page.GetByRole(AriaRole.Group, new PageGetByRoleOptions { Name = "Theme" });
            foreach (var (theme, dark) in new[] { ("Light", false), ("Dark", true), ("System", false) })
            {
                await themes.GetByRole(AriaRole.Button, new LocatorGetByRoleOptions { Name = theme, Exact = true }).ClickAsync();
                await Expect(themes.GetByRole(AriaRole.Button, new LocatorGetByRoleOptions { Name = theme, Exact = true })).ToHaveAttributeAsync("aria-pressed", "true");
                await (dark ? Expect(page.Locator("html")).ToHaveClassAsync(DarkClass()) : Expect(page.Locator("html")).Not.ToHaveClassAsync(DarkClass()));
                scans.Add(await ScanAsync(page, $"{theme.ToLowerInvariant()} theme"));
            }

            // System follows the browser's scheme, live.
            await page.EmulateMediaAsync(new PageEmulateMediaOptions { ColorScheme = ColorScheme.Dark });
            await Expect(page.Locator("html")).ToHaveClassAsync(DarkClass());
            scans.Add(await ScanAsync(page, "system theme, dark scheme"));
            await page.EmulateMediaAsync(new PageEmulateMediaOptions { ColorScheme = ColorScheme.Light });
            await Expect(page.Locator("html")).Not.ToHaveClassAsync(DarkClass());
            await page.CloseAsync();
        }

        await File.WriteAllLinesAsync(Path.Combine(run.Cluster.Records, "axe.txt"), scans, AcceptanceRun.Ct);
        run.Cluster.ShouldNotHaveLeakedSecrets();
    }

    [Theory]
    [MemberData(nameof(Widths))]
    [Trait("Req", "NFR-49")]
    public async Task EveryPageAndAction_IsUsableAtTheWidth(int width)
    {
        await using var run = await DashboardRun.StartAsync(apps, $"dashboard-width-{width}");
        var phone = width < 768;
        await using var context = await run.NewContextAsync(browser, new BrowserNewContextOptions
        {
            ViewportSize = new ViewportSize { Width = width, Height = 800 },
            IsMobile = phone,
            HasTouch = phone,
            ReducedMotion = ReducedMotion.Reduce,
        });
        var checkedControls = new List<string>();

        foreach (var url in await DashboardBrowser.PagesAsync(context, run.Dashboard, $"jobs/{run.Welcome}"))
        {
            var page = await DashboardBrowser.OpenAsync(context, url);
            (await page.EvaluateAsync<bool>("() => document.documentElement.scrollWidth <= document.documentElement.clientWidth"))
                .Should().BeTrue("{0} has no horizontal scroll at {1} px", url, width);
            foreach (var control in (await DashboardBrowser.ControlsAsync(page)).Where(c => !c.ScreenReaderOnly && !c.Disabled))
            {
                var element = DashboardBrowser.Locate(page, control);
                await element.ScrollIntoViewIfNeededAsync();
                var box = await element.BoundingBoxAsync();
                box.Should().NotBeNull();
                box!.X.Should().BeGreaterThanOrEqualTo(0, "{0} on {1} starts inside the {2} px viewport", control.Description, url, width);
                (box.X + box.Width).Should().BeLessThanOrEqualTo(width + 0.5f, "{0} on {1} ends inside the {2} px viewport", control.Description, url, width);

                // Playwright's actionability: visible, stable, enabled and not covered by another element.
                if (phone)
                {
                    await element.TapAsync(new LocatorTapOptions { Trial = true, Timeout = 5_000 });
                }
                else
                {
                    await element.ClickAsync(new LocatorClickOptions { Trial = true, Timeout = 5_000 });
                }

                checkedControls.Add($"{url} {control.Description}");
            }

            await page.ScreenshotAsync(new PageScreenshotOptions { Path = Path.Combine(run.Cluster.Records, $"{Slug(url)}.png"), FullPage = true });
            await page.CloseAsync();
        }

        await OperateAsync(run, context, phone ? Tap : Click, Fill);
        await File.WriteAllLinesAsync(Path.Combine(run.Cluster.Records, "controls.txt"), checkedControls, AcceptanceRun.Ct);
        run.Cluster.ShouldNotHaveLeakedSecrets();
    }

    [Fact]
    [Trait("Req", "NFR-50")]
    public async Task EveryPageAndAction_IsReachedAndOperatedWithTheKeyboardAlone_WithAVisibleFocus()
    {
        await using var run = await DashboardRun.StartAsync(apps, "dashboard-keyboard");
        await using var context = await run.NewContextAsync(browser, new BrowserNewContextOptions
        {
            ViewportSize = new ViewportSize { Width = 1440, Height = 900 },
            ReducedMotion = ReducedMotion.Reduce,
        });
        var visits = new List<string>();

        foreach (var url in await DashboardBrowser.PagesAsync(context, run.Dashboard, $"jobs/{run.Welcome}"))
        {
            var page = await DashboardBrowser.OpenAsync(context, url);
            var controls = (await DashboardBrowser.ControlsAsync(page)).Where(c => !c.Disabled).ToList();
            controls.Select(c => c.Description).Should().OnlyHaveUniqueItems("each control of {0} is told apart by its description", url);
            var unfocused = new Dictionary<string, byte[]>(StringComparer.Ordinal);
            foreach (var control in controls)
            {
                unfocused[control.Description] = await DashboardBrowser.ShotAsync(page, control);
            }

            await page.EvaluateAsync("() => window.scrollTo(0, 0)");
            var reached = new HashSet<string>(StringComparer.Ordinal);
            for (var i = 0; i < controls.Count + 20; i++)
            {
                await page.Keyboard.PressAsync("Tab");
                var description = await DashboardBrowser.FocusedAsync(page);
                if (description == "body")
                {
                    continue;
                }

                unfocused.Should().ContainKey(description, "Tab stops only at the controls of {0}", url);
                (await DashboardBrowser.ShotAsync(page, control: null)).Should().NotEqual(unfocused[description], "{0} on {1} looks different with the focus", description, url);
                reached.Add(description);
            }

            controls.Select(c => c.Description).Should().BeSubsetOf(reached, "Tab reaches every control of {0}", url);
            visits.Add($"{url}: Tab reached {reached.Count} controls: {string.Join("; ", reached)}");
            await page.CloseAsync();
        }

        // The skip link is the first stop, and moves the focus to the page's content.
        var skip = await DashboardBrowser.OpenAsync(context, run.Dashboard.ToString());
        await skip.Keyboard.PressAsync("Tab");
        (await DashboardBrowser.FocusedAsync(skip)).Should().Be("a \"Skip to content\"");
        await skip.Keyboard.PressAsync("Enter");
        (await skip.EvaluateAsync<string>("() => document.activeElement.id")).Should().Be("main");
        await skip.CloseAsync();

        await OperateAsync(run, context, Keyboard, Type);
        await File.WriteAllLinesAsync(Path.Combine(run.Cluster.Records, "keyboard.txt"), visits, AcceptanceRun.Ct);
        run.Cluster.ShouldNotHaveLeakedSecrets();
    }

    /// <summary>
    /// Every action of the M1 dashboard, each done with <paramref name="activate"/> on its control and
    /// <paramref name="enter"/> for text: navigation, the theme, the jobs filter and a job's page, triggering, editing,
    /// pausing and resuming a recurring job, pausing and resuming a queue (cancelling a confirmation first), and
    /// requeueing dead letters.
    /// </summary>
    private static async Task OperateAsync(DashboardRun run, IBrowserContext context, Func<IPage, ILocator, Task> activate, Func<IPage, ILocator, string, Task> enter)
    {
        var page = await DashboardBrowser.OpenAsync(context, run.Dashboard.ToString());

        await activate(page, page.GetByRole(AriaRole.Navigation).GetByRole(AriaRole.Link, new LocatorGetByRoleOptions { Name = "Jobs", Exact = true }));
        await Expect(page).ToHaveURLAsync(new Regex("#/jobs$"));
        await DashboardBrowser.LoadedAsync(page);

        var themes = page.GetByRole(AriaRole.Group, new PageGetByRoleOptions { Name = "Theme" });
        await activate(page, themes.GetByRole(AriaRole.Button, new LocatorGetByRoleOptions { Name = "Dark", Exact = true }));
        await Expect(page.Locator("html")).ToHaveClassAsync(DarkClass());
        await activate(page, themes.GetByRole(AriaRole.Button, new LocatorGetByRoleOptions { Name = "Light", Exact = true }));
        await Expect(page.Locator("html")).Not.ToHaveClassAsync(DarkClass());

        var state = page.Locator("#filter-state");
        await enter(page, state, "succeeded");
        await activate(page, page.GetByRole(AriaRole.Button, new PageGetByRoleOptions { Name = "Apply filters" }));
        await Expect(page).ToHaveURLAsync(new Regex("state=succeeded"));
        await activate(page, page.Locator($"tr[data-job-id='{run.Welcome}'] a").First);
        await Expect(page.GetByTestId("job-detail")).ToHaveAttributeAsync("data-job-id", run.Welcome, new LocatorAssertionsToHaveAttributeOptions { Timeout = DashboardBrowser.Timeout });

        await page.GotoAsync(run.Dashboard + "#/recurring");
        await DashboardBrowser.LoadedAsync(page);
        var nightly = page.Locator("[data-recurring='nightly-cleanup']");
        await activate(page, nightly.GetByRole(AriaRole.Button, new LocatorGetByRoleOptions { Name = "Trigger now nightly-cleanup" }));
        await Expect(nightly.GetByTestId("action-result")).ToContainTextAsync("started as job", new LocatorAssertionsToContainTextOptions { Timeout = DashboardBrowser.Timeout });
        // Edit opens the schedule form. The run's recurring jobs are declared in code without AllowRuntimeOverride, so
        // the form says the save is refused, and the save is: the server answers 409 and the page shows its reason.
        await activate(page, nightly.GetByRole(AriaRole.Button, new LocatorGetByRoleOptions { Name = "Edit nightly-cleanup" }));
        var form = nightly.GetByTestId("edit-form");
        await Expect(form).ToBeVisibleAsync(DashboardBrowser.Visible);
        await Expect(form.GetByTestId("not-editable")).ToHaveTextAsync("This job is defined in code, so an edit is refused unless it is marked AllowRuntimeOverride.");
        await enter(page, form.GetByLabel("Schedule", new LocatorGetByLabelOptions { Exact = true }), "0 4 * * *");
        await activate(page, form.GetByRole(AriaRole.Button, new LocatorGetByRoleOptions { Name = "Save the schedule of nightly-cleanup" }));
        await Expect(nightly.GetByTestId("action-error")).Not.ToBeEmptyAsync(new LocatorAssertionsToBeEmptyOptions { Timeout = DashboardBrowser.Timeout });
        await activate(page, form.GetByRole(AriaRole.Button, new LocatorGetByRoleOptions { Name = "Cancel the edit of nightly-cleanup" }));
        await Expect(form).ToHaveCountAsync(0);

        await activate(page, nightly.GetByRole(AriaRole.Button, new LocatorGetByRoleOptions { Name = "Pause nightly-cleanup" }));
        await activate(page, nightly.GetByTestId("confirm").GetByRole(AriaRole.Button, new LocatorGetByRoleOptions { Name = "Confirm pause of nightly-cleanup" }));
        await Expect(nightly.GetByTestId("action-result")).ToHaveTextAsync("Paused.", new LocatorAssertionsToHaveTextOptions { Timeout = DashboardBrowser.Timeout });
        await activate(page, nightly.GetByRole(AriaRole.Button, new LocatorGetByRoleOptions { Name = "Resume nightly-cleanup" }));
        await Expect(nightly.GetByTestId("action-result")).ToHaveTextAsync("Resumed.", new LocatorAssertionsToHaveTextOptions { Timeout = DashboardBrowser.Timeout });

        await page.GotoAsync(run.Dashboard + "#/queues");
        await DashboardBrowser.LoadedAsync(page);
        var name = DashboardRun.WaitingQueue;
        var queue = page.Locator($"tr[data-queue='{name}']");
        await activate(page, queue.GetByRole(AriaRole.Button, new LocatorGetByRoleOptions { Name = $"Pause {name}" }));
        await Expect(queue.GetByTestId("confirm")).ToContainTextAsync($"Pause queue {name}?");
        await activate(page, queue.GetByRole(AriaRole.Button, new LocatorGetByRoleOptions { Name = $"Cancel pause of queue {name}" }));
        await Expect(queue.GetByTestId("confirm")).ToHaveCountAsync(0);
        await activate(page, queue.GetByRole(AriaRole.Button, new LocatorGetByRoleOptions { Name = $"Pause {name}" }));
        await activate(page, queue.GetByRole(AriaRole.Button, new LocatorGetByRoleOptions { Name = $"Confirm pause of queue {name}" }));
        await Expect(queue.GetByTestId("action-result")).ToHaveTextAsync("Paused.", new LocatorAssertionsToHaveTextOptions { Timeout = DashboardBrowser.Timeout });
        await activate(page, queue.GetByRole(AriaRole.Button, new LocatorGetByRoleOptions { Name = $"Resume {name}" }));
        await Expect(queue.GetByTestId("action-result")).ToHaveTextAsync("Resumed.", new LocatorAssertionsToHaveTextOptions { Timeout = DashboardBrowser.Timeout });

        var deadLettered = await run.DeadLetterAsync();
        await page.GotoAsync(run.Dashboard + "#/dead-letters");
        await DashboardBrowser.LoadedAsync(page);
        await Expect(page.GetByTestId("dead-letters").Locator($"tr[data-job-id='{deadLettered}']")).ToBeVisibleAsync(DashboardBrowser.Visible);
        var requeue = page.GetByTestId("requeue");
        await enter(page, requeue.GetByLabel("Queue", new LocatorGetByLabelOptions { Exact = true }), "default");
        await activate(page, requeue.GetByRole(AriaRole.Button, new LocatorGetByRoleOptions { Name = "Requeue dead-lettered jobs" }));
        await Expect(requeue.GetByTestId("confirm")).ToContainTextAsync("Requeue every dead-lettered job in queue default?");
        await activate(page, requeue.GetByRole(AriaRole.Button, new LocatorGetByRoleOptions { Name = "Confirm requeue of dead-lettered jobs" }));
        await Expect(requeue.GetByTestId("action-result").Locator("[data-requeued]")).ToBeVisibleAsync(DashboardBrowser.Visible);
        int.Parse((await requeue.GetByTestId("action-result").Locator("[data-requeued]").GetAttributeAsync("data-requeued"))!, CultureInfo.InvariantCulture)
            .Should().BePositive("the dead letters of queue default were requeued");
        await page.CloseAsync();
    }

    private static Task Click(IPage page, ILocator control) => control.ClickAsync();

    private static Task Tap(IPage page, ILocator control) => control.TapAsync();

    private static async Task Keyboard(IPage page, ILocator control)
    {
        await DashboardBrowser.TabToAsync(page, control);
        await page.Keyboard.PressAsync("Enter");
    }

    private static async Task Fill(IPage page, ILocator field, string value)
    {
        if (await field.EvaluateAsync<string>("element => element.tagName") == "SELECT")
        {
            await field.SelectOptionAsync(value);
        }
        else
        {
            await field.FillAsync(value);
        }
    }

    // A select changes with the arrow keys, a text field takes what is typed; either is reached with Tab.
    private static async Task Type(IPage page, ILocator field, string value)
    {
        await DashboardBrowser.TabToAsync(page, field);
        if (await field.EvaluateAsync<string>("element => element.tagName") == "SELECT")
        {
            for (var i = 0; i < 20 && await field.InputValueAsync() != value; i++)
            {
                await page.Keyboard.PressAsync("ArrowDown");
            }

            (await field.InputValueAsync()).Should().Be(value);
        }
        else
        {
            await page.Keyboard.PressAsync("ControlOrMeta+A");
            await page.Keyboard.TypeAsync(value);
        }
    }

    [GeneratedRegex(@"\bdark\b")]
    private static partial Regex DarkClass();

    private static async Task<string> ScanAsync(IPage page, string theme)
    {
        var result = await page.RunAxe(new AxeRunOptions { RunOnly = new RunOnlyOptions { Type = "tag", Values = WcagTags } });
        result.Violations.Should().BeEmpty(
            "{0} in the {1}: {2}",
            page.Url,
            theme,
            string.Join("; ", result.Violations.Select(v => $"{v.Id} ({v.Impact}): {v.Help} at {string.Join(", ", v.Nodes.Select(n => n.Html))}")));
        result.Passes.Should().NotBeEmpty();
        return $"{page.Url} in the {theme}: {result.Violations.Length} violations, {result.Passes.Length} rules passed";
    }

    private static string Slug(string url) => url[(url.IndexOf('#', StringComparison.Ordinal) + 1)..].Trim('/').Replace('/', '-') is { Length: > 0 } slug ? slug : "overview";
}
