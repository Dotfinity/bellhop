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
/// no-worker banner once the last worker has stopped and the pages the M1 run fills; and automated passes over every
/// page and action of the full dashboard, on an M2 cluster (<see cref="M2DashboardRun"/>), for the three themes, the four
/// widths and the keyboard. Each pass records a row per page and per group of actions in its record.md. These passes
/// are scripted checks run by the test, not the manual pass of a person.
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
        await using var run = await M2DashboardRun.StartAsync(apps, M2Store.Postgres, "dashboard-themes");
        var record = run.Cluster.Record;
        await using var context = await run.NewContextAsync(browser, new BrowserNewContextOptions { ColorScheme = ColorScheme.Light, ReducedMotion = ReducedMotion.Reduce });
        var scans = new List<string>();

        foreach (var url in await run.PagesAsync(context))
        {
            await record.StepAsync(
                $"Themes {Fragment(url)}",
                "NFR-48: Light, Dark and System each pressed and applied; System follows the browser's scheme live; axe (WCAG 2.2 AA) finds no violation in light, dark, system and system with the dark scheme",
                async observed =>
                {
                    var page = await DashboardBrowser.OpenAsync(context, url);
                    try
                    {
                        var themes = page.GetByRole(AriaRole.Group, new PageGetByRoleOptions { Name = "Theme" });
                        foreach (var (theme, dark) in new[] { ("Light", false), ("Dark", true), ("System", false) })
                        {
                            await themes.GetByRole(AriaRole.Button, new LocatorGetByRoleOptions { Name = theme, Exact = true }).ClickAsync();
                            await Expect(themes.GetByRole(AriaRole.Button, new LocatorGetByRoleOptions { Name = theme, Exact = true })).ToHaveAttributeAsync("aria-pressed", "true");
                            await (dark ? Expect(page.Locator("html")).ToHaveClassAsync(DarkClass()) : Expect(page.Locator("html")).Not.ToHaveClassAsync(DarkClass()));
                            observed.Add(await ScanAsync(page, $"{theme.ToLowerInvariant()} theme", scans));
                        }

                        // System follows the browser's scheme, live.
                        await page.EmulateMediaAsync(new PageEmulateMediaOptions { ColorScheme = ColorScheme.Dark });
                        await Expect(page.Locator("html")).ToHaveClassAsync(DarkClass());
                        observed.Add(await ScanAsync(page, "system theme, dark scheme", scans));
                        await page.EmulateMediaAsync(new PageEmulateMediaOptions { ColorScheme = ColorScheme.Light });
                        await Expect(page.Locator("html")).Not.ToHaveClassAsync(DarkClass());
                    }
                    finally
                    {
                        await page.CloseAsync();
                    }
                });
        }

        await File.WriteAllLinesAsync(Path.Combine(run.Cluster.Records, "axe.txt"), scans, AcceptanceRun.Ct);
        run.Cluster.ShouldNotHaveLeakedSecrets();
        record.ShouldHavePassedEveryStep();
    }

    [Theory]
    [MemberData(nameof(Widths))]
    [Trait("Req", "NFR-49")]
    public async Task EveryPageAndAction_IsUsableAtTheWidth(int width)
    {
        await using var run = await M2DashboardRun.StartAsync(apps, M2Store.Postgres, $"dashboard-width-{width}");
        var record = run.Cluster.Record;
        var phone = width < 768;
        await using var context = await run.NewContextAsync(browser, new BrowserNewContextOptions
        {
            ViewportSize = new ViewportSize { Width = width, Height = 800 },
            IsMobile = phone,
            HasTouch = phone,
            ReducedMotion = ReducedMotion.Reduce,
        });
        var checkedControls = new List<string>();

        foreach (var url in await run.PagesAsync(context))
        {
            await record.StepAsync(
                $"Width {width} px {Fragment(url)}",
                "NFR-49: no horizontal scroll; every rendered control lies inside the viewport and passes Playwright's actionability checks (visible, stable, enabled, not covered)",
                async observed =>
                {
                    var page = await DashboardBrowser.OpenAsync(context, url);
                    try
                    {
                        (await page.EvaluateAsync<bool>("() => document.documentElement.scrollWidth <= document.documentElement.clientWidth"))
                            .Should().BeTrue("{0} has no horizontal scroll at {1} px", url, width);
                        var controls = (await DashboardBrowser.ControlsAsync(page)).Where(c => !c.ScreenReaderOnly && !c.Disabled).ToList();
                        foreach (var control in controls)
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

                        observed.Add($"{controls.Count} controls inside the viewport and actionable");
                    }
                    finally
                    {
                        await page.ScreenshotAsync(new PageScreenshotOptions { Path = Path.Combine(run.Cluster.Records, $"{Slug(url)}.png"), FullPage = true });
                        await page.CloseAsync();
                    }
                });
        }

        await OperateAsync(run, context, $"NFR-49, at {width} px, by {(phone ? "tap" : "click")}", phone ? Tap : Click, Fill);
        await File.WriteAllLinesAsync(Path.Combine(run.Cluster.Records, "controls.txt"), checkedControls, AcceptanceRun.Ct);
        run.Cluster.ShouldNotHaveLeakedSecrets();
        record.ShouldHavePassedEveryStep();
    }

    [Fact]
    [Trait("Req", "NFR-50")]
    public async Task EveryPageAndAction_IsReachedAndOperatedWithTheKeyboardAlone_WithAVisibleFocus()
    {
        await using var run = await M2DashboardRun.StartAsync(apps, M2Store.Postgres, "dashboard-keyboard");
        var record = run.Cluster.Record;
        await using var context = await run.NewContextAsync(browser, new BrowserNewContextOptions
        {
            ViewportSize = new ViewportSize { Width = 1440, Height = 900 },
            ReducedMotion = ReducedMotion.Reduce,
        });
        var visits = new List<string>();

        foreach (var url in await run.PagesAsync(context))
        {
            await record.StepAsync(
                $"Keyboard {Fragment(url)}",
                "NFR-50: Tab reaches every control of the page and stops at nothing else, and each control looks different with the focus",
                async observed =>
                {
                    var page = await DashboardBrowser.OpenAsync(context, url);
                    try
                    {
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

                        // Tab stops at a radio group's checked button only; the arrow keys reach the others, as the
                        // launch action does.
                        var tabbed = new List<string>();
                        foreach (var control in controls)
                        {
                            if (!await DashboardBrowser.Locate(page, control).EvaluateAsync<bool>("element => element.type === 'radio' && !element.checked"))
                            {
                                tabbed.Add(control.Description);
                            }
                        }

                        tabbed.Should().BeSubsetOf(reached, "Tab reaches every control of {0}", url);
                        visits.Add($"{url}: Tab reached {reached.Count} controls: {string.Join("; ", reached)}");
                        observed.Add($"Tab reached all {reached.Count} controls, each with a visible focus");
                    }
                    finally
                    {
                        await page.CloseAsync();
                    }
                });
        }

        await record.StepAsync("Keyboard skip link", "NFR-50: the skip link is the first stop, and Enter moves the focus to the page's content", async observed =>
        {
            var skip = await DashboardBrowser.OpenAsync(context, run.Dashboard.ToString());
            await skip.Keyboard.PressAsync("Tab");
            var first = await DashboardBrowser.FocusedAsync(skip);
            await skip.Keyboard.PressAsync("Enter");
            var focused = await skip.EvaluateAsync<string>("() => document.activeElement.id");
            observed.Add($"first stop {first}; after Enter the focus is on #{focused}");
            await skip.CloseAsync();
            first.Should().Be("a \"Skip to content\"");
            focused.Should().Be("main");
        });

        await OperateAsync(run, context, "NFR-50, with the keyboard alone", Keyboard, Type);
        await File.WriteAllLinesAsync(Path.Combine(run.Cluster.Records, "keyboard.txt"), visits, AcceptanceRun.Ct);
        run.Cluster.ShouldNotHaveLeakedSecrets();
        record.ShouldHavePassedEveryStep();
    }

    /// <summary>
    /// Every action of the full dashboard, each group a step of the run's record, each done with
    /// <paramref name="activate"/> on its control and <paramref name="enter"/> for text: navigation, the theme, the jobs
    /// filter and a job's page; triggering, editing, resuming and pausing a recurring job, and opening its page; pausing
    /// and resuming a queue, cancelling a confirmation first; requeueing dead letters; searching a job's captured log and
    /// following its relations; launching with Run now and with Make recurring, whose schedule preview shows; refreshing
    /// the tags; setting a key's Max; and creating and revoking an API key.
    /// </summary>
    private static async Task OperateAsync(M2DashboardRun run, IBrowserContext context, string how, Func<IPage, ILocator, Task> activate, Func<IPage, ILocator, string, Task> enter)
    {
        var record = run.Cluster.Record;
        var dashboard = run.Dashboard.ToString();
        var recurring = M2DashboardRun.Recurring;
        var timeout = new LocatorAssertionsToHaveTextOptions { Timeout = DashboardBrowser.Timeout };

        async Task ActAsync(string action, string fragment, Func<IPage, Task<string>> act) =>
            await record.StepAsync($"Action: {action}", $"{how}: {action}", async observed =>
            {
                var page = await DashboardBrowser.OpenAsync(context, dashboard + fragment);
                try
                {
                    observed.Add(await act(page));
                }
                finally
                {
                    await page.CloseAsync();
                }
            });

        await ActAsync("navigation, theme, jobs filter and a job's page", "", async page =>
        {
            await activate(page, page.GetByRole(AriaRole.Navigation).GetByRole(AriaRole.Link, new LocatorGetByRoleOptions { Name = "Jobs", Exact = true }));
            await Expect(page).ToHaveURLAsync(new Regex("#/jobs$"));
            await DashboardBrowser.LoadedAsync(page);

            var themes = page.GetByRole(AriaRole.Group, new PageGetByRoleOptions { Name = "Theme" });
            await activate(page, themes.GetByRole(AriaRole.Button, new LocatorGetByRoleOptions { Name = "Dark", Exact = true }));
            await Expect(page.Locator("html")).ToHaveClassAsync(DarkClass());
            await activate(page, themes.GetByRole(AriaRole.Button, new LocatorGetByRoleOptions { Name = "Light", Exact = true }));
            await Expect(page.Locator("html")).Not.ToHaveClassAsync(DarkClass());

            await enter(page, page.Locator("#filter-state"), "succeeded");
            await activate(page, page.GetByRole(AriaRole.Button, new PageGetByRoleOptions { Name = "Apply filters" }));
            await Expect(page).ToHaveURLAsync(new Regex("state=succeeded"));
            await activate(page, page.Locator($"tr[data-job-id='{run.Succeeded}'] a").First);
            await Expect(page.GetByTestId("job-detail")).ToHaveAttributeAsync("data-job-id", run.Succeeded, new LocatorAssertionsToHaveAttributeOptions { Timeout = DashboardBrowser.Timeout });
            return $"Jobs, Dark, Light, the succeeded filter and job {run.Succeeded}'s page";
        });

        await ActAsync("recurring job: trigger, edit, resume, pause and its page", "#/recurring", async page =>
        {
            var row = page.Locator($"[data-recurring='{recurring}']");
            await activate(page, row.GetByRole(AriaRole.Button, new LocatorGetByRoleOptions { Name = $"Trigger now {recurring}" }));
            await Expect(row.GetByTestId("action-result")).ToContainTextAsync("started as job", new LocatorAssertionsToContainTextOptions { Timeout = DashboardBrowser.Timeout });
            // The run's recurring job is declared in code without AllowRuntimeOverride, so the form says the save is
            // refused, and the save is: the server answers 409 and the page shows its reason.
            await activate(page, row.GetByRole(AriaRole.Button, new LocatorGetByRoleOptions { Name = $"Edit {recurring}" }));
            var form = row.GetByTestId("edit-form");
            await Expect(form).ToBeVisibleAsync(DashboardBrowser.Visible);
            await Expect(form.GetByTestId("not-editable")).ToHaveTextAsync("This job is defined in code, so an edit is refused unless it is marked AllowRuntimeOverride.");
            await enter(page, form.GetByLabel("Schedule", new LocatorGetByLabelOptions { Exact = true }), "@every 00:00:05");
            await activate(page, form.GetByRole(AriaRole.Button, new LocatorGetByRoleOptions { Name = $"Save the schedule of {recurring}" }));
            await Expect(row.GetByTestId("action-error")).Not.ToBeEmptyAsync(new LocatorAssertionsToBeEmptyOptions { Timeout = DashboardBrowser.Timeout });
            var refused = await row.GetByTestId("action-error").InnerTextAsync();
            await activate(page, form.GetByRole(AriaRole.Button, new LocatorGetByRoleOptions { Name = $"Cancel the edit of {recurring}" }));
            await Expect(form).ToHaveCountAsync(0);

            // The run paused the job, so it is resumed first and paused again, which leaves the pages still.
            await activate(page, row.GetByRole(AriaRole.Button, new LocatorGetByRoleOptions { Name = $"Resume {recurring}" }));
            await Expect(row.GetByTestId("action-result")).ToHaveTextAsync("Resumed.", timeout);
            await activate(page, row.GetByRole(AriaRole.Button, new LocatorGetByRoleOptions { Name = $"Pause {recurring}" }));
            await activate(page, row.GetByTestId("confirm").GetByRole(AriaRole.Button, new LocatorGetByRoleOptions { Name = $"Confirm pause of {recurring}" }));
            await Expect(row.GetByTestId("action-result")).ToHaveTextAsync("Paused.", timeout);

            await activate(page, row.GetByTestId("recurring-job-link"));
            await Expect(page.GetByTestId("recurring-job-name")).ToHaveTextAsync(recurring, timeout);
            return $"triggered, edit refused (\"{refused}\"), resumed, paused, and its page opened";
        });

        await ActAsync("queue: pause, cancelled first, and resume", "#/queues", async page =>
        {
            var name = M2DashboardRun.WaitingQueue;
            var queue = page.Locator($"tr[data-queue='{name}']");
            await activate(page, queue.GetByRole(AriaRole.Button, new LocatorGetByRoleOptions { Name = $"Pause {name}" }));
            await Expect(queue.GetByTestId("confirm")).ToContainTextAsync($"Pause queue {name}?");
            await activate(page, queue.GetByRole(AriaRole.Button, new LocatorGetByRoleOptions { Name = $"Cancel pause of queue {name}" }));
            await Expect(queue.GetByTestId("confirm")).ToHaveCountAsync(0);
            await activate(page, queue.GetByRole(AriaRole.Button, new LocatorGetByRoleOptions { Name = $"Pause {name}" }));
            await activate(page, queue.GetByRole(AriaRole.Button, new LocatorGetByRoleOptions { Name = $"Confirm pause of queue {name}" }));
            await Expect(queue.GetByTestId("action-result")).ToHaveTextAsync("Paused.", timeout);
            await activate(page, queue.GetByRole(AriaRole.Button, new LocatorGetByRoleOptions { Name = $"Resume {name}" }));
            await Expect(queue.GetByTestId("action-result")).ToHaveTextAsync("Resumed.", timeout);
            return $"queue {name} paused after a cancelled confirmation, then resumed";
        });

        var deadLettered = await run.DeadLetterAsync();
        await ActAsync("dead letters: requeue", "#/dead-letters", async page =>
        {
            await Expect(page.GetByTestId("dead-letters").Locator($"tr[data-job-id='{deadLettered}']")).ToBeVisibleAsync(DashboardBrowser.Visible);
            var requeue = page.GetByTestId("requeue");
            await enter(page, requeue.GetByLabel("Queue", new LocatorGetByLabelOptions { Exact = true }), "default");
            await activate(page, requeue.GetByRole(AriaRole.Button, new LocatorGetByRoleOptions { Name = "Requeue dead-lettered jobs" }));
            await Expect(requeue.GetByTestId("confirm")).ToContainTextAsync("Requeue every dead-lettered job in queue default?");
            await activate(page, requeue.GetByRole(AriaRole.Button, new LocatorGetByRoleOptions { Name = "Confirm requeue of dead-lettered jobs" }));
            var result = requeue.GetByTestId("action-result").Locator("[data-requeued]");
            await Expect(result).ToBeVisibleAsync(DashboardBrowser.Visible);
            var requeued = int.Parse((await result.GetAttributeAsync("data-requeued"))!, CultureInfo.InvariantCulture);
            requeued.Should().BePositive("the dead letters of queue default were requeued");
            return $"{requeued} dead letters of queue default requeued";
        });

        await ActAsync("a job's page: search the captured log", $"#/jobs/{run.Reported}", async page =>
        {
            await enter(page, page.GetByTestId("job-log-search"), "Halfway");
            var lines = page.GetByTestId("job-logs").GetByTestId("job-log-line");
            await Expect(lines).ToHaveCountAsync(1, new LocatorAssertionsToHaveCountOptions { Timeout = DashboardBrowser.Timeout });
            await Expect(lines).ToContainTextAsync("Halfway through r1.");
            return $"searching Halfway: \"{OneLine(await page.GetByTestId("job-log-search-status").InnerTextAsync())}\"";
        });

        await ActAsync("a job's page: follow a relation", $"#/jobs/{run.Tagged}", async page =>
        {
            await activate(page, page.GetByTestId("job-graph").Locator($"a[data-job-id='{run.Continuation}']"));
            await Expect(page.GetByTestId("job-detail")).ToHaveAttributeAsync("data-job-id", run.Continuation, new LocatorAssertionsToHaveAttributeOptions { Timeout = DashboardBrowser.Timeout });
            return $"from job {run.Tagged} to its continuation {run.Continuation}";
        });

        await ActAsync("launch with Run now", "#/launch", async page =>
        {
            await enter(page, page.Locator("#launch-job-type"), "m2-step");
            await enter(page, page.GetByTestId("launch-form").Locator("[data-field] input").First, "launched-now");
            await activate(page, page.GetByTestId("launch-submit"));
            var result = page.GetByTestId("launch-result");
            await Expect(result).ToHaveAttributeAsync("data-launch-kind", "now", new LocatorAssertionsToHaveAttributeOptions { Timeout = DashboardBrowser.Timeout });
            return $"\"{OneLine(await result.InnerTextAsync())}\"";
        });

        await ActAsync("launch with Make recurring, its schedule previewed", "#/launch", async page =>
        {
            await enter(page, page.Locator("#launch-job-type"), "m2-step");
            await enter(page, page.GetByTestId("launch-form").Locator("[data-field] input").First, "launched-recurring");
            await activate(page, page.GetByTestId("launch-mode-recurring"));
            await enter(page, page.Locator("#launch-recurring-name"), "built-weekly");
            await enter(page, page.Locator("#launch-recurring-schedule"), "0 9 * * 1");
            await Expect(page.GetByTestId("schedule-preview").Locator("li")).ToHaveCountAsync(5, new LocatorAssertionsToHaveCountOptions { Timeout = DashboardBrowser.Timeout });
            var preview = OneLine(await page.GetByTestId("schedule-preview").InnerTextAsync());
            await activate(page, page.GetByTestId("launch-submit"));
            var result = page.GetByTestId("launch-result");
            await Expect(result).ToHaveAttributeAsync("data-launch-kind", "recurring", new LocatorAssertionsToHaveAttributeOptions { Timeout = DashboardBrowser.Timeout });
            return $"preview {preview}; \"{OneLine(await result.InnerTextAsync())}\"";
        });

        await ActAsync("tags: refresh", "#/tags", async page =>
        {
            await activate(page, page.GetByTestId("tags-refresh"));
            await Expect(page.Locator("tr[data-tag='order:t1']")).ToBeVisibleAsync(DashboardBrowser.Visible);
            return $"refreshed: {await page.Locator("tr[data-tag]").CountAsync()} tags";
        });

        await ActAsync("throttles: set a key's Max", "#/throttles", async page =>
        {
            var other = page.GetByTestId("other-key");
            await enter(page, other.GetByLabel("Key", new LocatorGetByLabelOptions { Exact = true }), "built-key");
            await enter(page, other.GetByLabel("Concurrency Max", new LocatorGetByLabelOptions { Exact = true }), "3");
            await activate(page, other.GetByRole(AriaRole.Button, new LocatorGetByRoleOptions { Name = "Save Max of the key" }));
            await Expect(other.GetByTestId("action-result")).ToContainTextAsync("Set the Max of built-key to 3", new LocatorAssertionsToContainTextOptions { Timeout = DashboardBrowser.Timeout });
            await Expect(page.Locator("tr[data-throttle-key='built-key'] [data-max]")).ToHaveAttributeAsync("data-max", "3", new LocatorAssertionsToHaveAttributeOptions { Timeout = DashboardBrowser.Timeout });
            return "built-key listed with Max 3";
        });

        await ActAsync("API keys: create and revoke", "#/api-keys", async page =>
        {
            await enter(page, page.Locator("#create-key-name"), "built-key");
            await enter(page, page.Locator("#create-key-scope"), "view");
            await activate(page, page.GetByTestId("create-key").GetByRole(AriaRole.Button, new LocatorGetByRoleOptions { Name = "Create API key" }));
            await Expect(page.GetByTestId("new-key-value")).ToBeVisibleAsync(DashboardBrowser.Visible);
            var row = page.Locator("tr[data-api-key='built-key']");
            await Expect(row).ToHaveAttributeAsync("data-api-key-state", "active", new LocatorAssertionsToHaveAttributeOptions { Timeout = DashboardBrowser.Timeout });
            await activate(page, row.GetByRole(AriaRole.Button, new LocatorGetByRoleOptions { Name = "Revoke built-key" }));
            await activate(page, row.GetByRole(AriaRole.Button, new LocatorGetByRoleOptions { Name = "Confirm revoke of API key built-key" }));
            await Expect(row.GetByTestId("action-result")).ToHaveTextAsync("Revoked.", timeout);
            return "built-key created, shown once, and revoked";
        });
    }

    private static Task Click(IPage page, ILocator control) => control.ClickAsync();

    private static Task Tap(IPage page, ILocator control) => control.TapAsync();

    // Enter on what Tab reaches; a radio button is chosen as a keyboard user chooses one: Tab stops at its group's
    // checked button, and the arrow keys move the choice.
    private static async Task Keyboard(IPage page, ILocator control)
    {
        if (await control.EvaluateAsync<bool>("element => element.type === 'radio'"))
        {
            var group = await control.GetAttributeAsync("name");
            await DashboardBrowser.TabToAsync(page, page.Locator($"input[type=radio][name='{group}']:checked"));
            for (var i = 0; i < 10 && !await control.IsCheckedAsync(); i++)
            {
                await page.Keyboard.PressAsync("ArrowRight");
            }

            (await control.IsCheckedAsync()).Should().BeTrue("the arrow keys reach every radio button of a group");
            return;
        }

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

    // A select changes with the arrow keys, down and then up, a text field takes what is typed; either is reached with Tab.
    private static async Task Type(IPage page, ILocator field, string value)
    {
        await DashboardBrowser.TabToAsync(page, field);
        if (await field.EvaluateAsync<string>("element => element.tagName") == "SELECT")
        {
            foreach (var key in new[] { "ArrowDown", "ArrowUp" })
            {
                for (var i = 0; i < 40 && await field.InputValueAsync() != value; i++)
                {
                    await page.Keyboard.PressAsync(key);
                }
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

    private static async Task<string> ScanAsync(IPage page, string theme, List<string> scans)
    {
        var result = await page.RunAxe(new AxeRunOptions { RunOnly = new RunOnlyOptions { Type = "tag", Values = WcagTags } });
        var line = $"{page.Url} in the {theme}: {result.Violations.Length} violations, {result.Passes.Length} rules passed";
        scans.Add(line);
        result.Violations.Should().BeEmpty(
            "{0} in the {1}: {2}",
            page.Url,
            theme,
            string.Join("; ", result.Violations.Select(v => $"{v.Id} ({v.Impact}): {v.Help} at {string.Join(", ", v.Nodes.Select(n => n.Html))}")));
        result.Passes.Should().NotBeEmpty();
        return $"{theme}: 0 violations, {result.Passes.Length} rules passed";
    }

    private static string Fragment(string url) => new Uri(url).Fragment is { Length: > 0 } fragment ? fragment : "#/";

    private static string Slug(string url) => url[(url.IndexOf('#', StringComparison.Ordinal) + 1)..].Trim('/').Replace('/', '-') is { Length: > 0 } slug ? slug : "overview";

    private static string OneLine(string text) => string.Join(' ', text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
}
