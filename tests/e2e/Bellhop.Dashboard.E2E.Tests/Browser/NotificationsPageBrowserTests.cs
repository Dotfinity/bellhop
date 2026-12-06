using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Bellhop.Notifications;
using Deque.AxeCore.Commons;
using Deque.AxeCore.Playwright;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Bellhop.Dashboard.Tests.Browser;

/// <summary>
/// The notifications page in a browser: the warning while no node holds the notification lease, the rules its holder
/// published with their settings, origin and cooldown, kept live without a reload; send test on each rule for an
/// operator, and the failed and recent deliveries written as text; at every width, in every theme and with the keyboard
/// alone.
/// </summary>
public sealed partial class NotificationsPageBrowserTests(BrowserFixture browser)
{
    private const string _noLeaseTitle =
        "No node with the alerts registration holds the notification lease, so no notification rule is evaluated.";

    /// <summary>What can be operated on a page: every link, button, form field and focusable element.</summary>
    private const string _interactive = "a[href], button, input, select, textarea, [tabindex]:not([tabindex='-1'])";

    // A JavaScript expression over `element`: its tag, its id when it has one, and its accessible name or text.
    private const string _describeElement =
        "`${element.tagName.toLowerCase()}${element.id ? '#' + element.id : ''} \"${(element.getAttribute('aria-label') || element.innerText || element.getAttribute('name') || '').trim().replace(/\\s+/g, ' ').slice(0, 60)}\"`";

    // Each table scrolled sideways, with its width and the widest cell text in it.
    private const string _overflowingTables =
        """
        () => [...document.querySelectorAll('[data-slot=table-container]')].filter(t => t.scrollWidth > t.clientWidth).map(t => {
            const widest = [...t.querySelectorAll('td span, th span, td code')].reduce((w, e) => e.scrollWidth > (w?.scrollWidth ?? 0) ? e : w, null);
            return `${t.closest('[data-testid]')?.dataset.testid ?? 'table'} is ${t.scrollWidth} px wide in ${t.clientWidth} px; widest ${widest?.dataset.testid ?? widest?.tagName} ${widest?.scrollWidth} px`;
        })
        """;

    public static TheoryData<int> Widths => [360, 768, 1024, 1440];

    [Fact]
    [Trait("Req", "REQ-410")]
    public async Task WhenNoRuleIsPublished_ThePageSaysSoPlainly_WithoutTheWarning_AsADeploymentWithoutAlertsHasNoRuleToMiss()
    {
        await using var host = await BrowserHost.StartAsync();
        await using var context = await browser.NewContextAsync();
        var page = await context.NewPageAsync();

        await page.GotoAsync(NotificationsUrl(host));

        await Expect(page.GetByTestId("notification-rules-empty")).ToHaveTextAsync(
            "No node with the alerts registration has published notification rules to this store.", new LocatorAssertionsToHaveTextOptions { Timeout = DashboardPages.Timeout });
        await Expect(Banner(page)).ToHaveCountAsync(0);
        await Expect(page.GetByTestId("notification-rules")).ToHaveCountAsync(0);
        await Expect(page.GetByTestId("lease")).ToHaveCountAsync(0);
        (await page.TitleAsync()).Should().Be("Notifications · Bellhop");

        // A holder that had no rule, and left: still nothing to evaluate, so still no warning.
        await host.PublishRulesAsync([], holdLease: false);

        await Expect(page.GetByTestId("notification-rules-empty")).ToHaveTextAsync(
            new Regex($@"^Node {NotificationExamples.Node} published no notification rule at .+ UTC\.$"), new LocatorAssertionsToHaveTextOptions { Timeout = DashboardPages.Timeout });
        await Expect(Banner(page)).ToHaveCountAsync(0);
        await Expect(page.GetByTestId("notification-rules")).ToHaveCountAsync(0);
    }

    [Fact]
    [Trait("Req", "REQ-410")]
    public async Task TheRulesTheLeaseHolderPublished_AreEachListedOnce_WithTheirSettingsOriginAndCooldown_AndNoWarning()
    {
        await using var host = await BrowserHost.StartAsync();
        await host.PublishRulesAsync(NotificationExamples.Rules, holdLease: true);
        await using var context = await browser.NewContextAsync();
        var page = await context.NewPageAsync();

        await page.GotoAsync(NotificationsUrl(host));

        await Expect(page.GetByTestId("notification-rules")).ToBeVisibleAsync(DashboardPages.Visible);
        await Expect(Banner(page)).ToHaveCountAsync(0);
        await Expect(page.GetByTestId("lease")).ToHaveAttributeAsync("data-node", NotificationExamples.Node);
        await Expect(page.GetByTestId("published")).ToContainTextAsync($"Published by node {NotificationExamples.Node} at ");
        (await page.Locator("tr[data-rule]").EvaluateAllAsync<string[]>("rows => rows.map(r => r.dataset.rule)"))
            .Should().Equal(NotificationExamples.Rules.Select(r => r.Rule.Name).Order(StringComparer.Ordinal));

        await ShouldListAsync(page, "dead-letters", "code", "Code", overrides: true, ["Dead-lettered job"], "ops-mail", "00:10:00", "10 min");
        await Expect(Row(page, "dead-letters").GetByTestId("rule-overrides")).ToHaveTextAsync("Replaces the configuration's rule");
        await Expect(Row(page, "dead-letters").GetByTestId("rule-template")).ToHaveTextAsync("Job {subject} was dead-lettered after {attempts} attempts.");
        await Expect(page.GetByTestId("rule-overrides")).ToHaveCountAsync(1, new LocatorAssertionsToHaveCountOptions { Timeout = DashboardPages.Timeout });
        await ShouldListAsync(page, "failing-imports", "configuration", "Configuration", overrides: false,
            ["Failure rate", "Above 25% of attempts failed", "Over 5 min"], "ops-alerts-webhook-production-eu-west-1", "00:30:00", "30 min");
        await Expect(Row(page, "failing-imports")).ToContainTextAsync("The channel's own message");
        await ShouldListAsync(page, "late-nightly-report", "code", "Code", overrides: false, ["Recurring job late", "Late by more than 10 min"], "ops-mail", "00:10:00", "10 min");
        await ShouldListAsync(page, "lost-node", "configuration", "Configuration", overrides: false, ["Node lost"], "pager", "00:10:00", "10 min");
        await ShouldListAsync(page, "mail-backlog", "configuration", "Configuration", overrides: false,
            ["Queue depth", "Above 1,000 enqueued jobs"], "ops-chat", "1.06:00:00", "1 d 6 h");
        await ShouldListAsync(page, "retrying-payments", "code", "Code", overrides: false, ["Repeated failures", "When attempt 3 fails"], "pager", "00:10:00", "10 min");
        await ShouldListAsync(page, "starved-tenant", "code", "Code", overrides: false, ["Throttle starved", "Waiting more than 15 min"], "ops-chat", "00:10:00", "10 min");
        // The open Development dashboard operates at loopback, so each rule offers send test, and nothing else does.
        (await page.Locator("main").GetByRole(AriaRole.Button).AllInnerTextsAsync()).Select(t => WhiteSpace().Replace(t, " ").Trim())
            .Should().Equal(NotificationExamples.Rules.OrderBy(r => r.Rule.Name, StringComparer.Ordinal).Select(r => $"Send test {r.Rule.Name}"));
    }

    [Fact]
    [Trait("Req", "REQ-410")]
    public async Task WhenTheHolderReleasesTheLease_ThePageWarnsWithoutAReload_KeepsListingItsRules_AndStopsWhenANodeTakesItAgain()
    {
        await using var host = await BrowserHost.StartAsync();
        await host.PublishRulesAsync(NotificationExamples.Rules, holdLease: true);
        await using var context = await browser.NewContextAsync();
        var page = await context.NewPageAsync();
        var navigations = 0;
        page.FrameNavigated += (_, frame) =>
        {
            if (frame == page.MainFrame)
            {
                Interlocked.Increment(ref navigations);
            }
        };
        await page.GotoAsync(NotificationsUrl(host));
        await Expect(page.GetByTestId("lease")).ToBeVisibleAsync(DashboardPages.Visible);

        await host.ReleaseNotificationLeaseAsync();

        await Expect(Banner(page)).ToBeVisibleAsync(DashboardPages.Visible);
        await Expect(Banner(page).Locator("[data-slot=alert-title]")).ToHaveTextAsync(_noLeaseTitle);
        await Expect(page.GetByTestId("no-lease-detail")).ToContainTextAsync($"Node {NotificationExamples.Node}, the last to hold the lease, published the rules below at ");
        await Expect(page.Locator("tr[data-rule]")).ToHaveCountAsync(NotificationExamples.Rules.Count);
        await Expect(page.GetByTestId("lease")).ToHaveCountAsync(0);

        await host.PublishRulesAsync(NotificationExamples.Rules, holdLease: true);

        await Expect(page.GetByTestId("lease")).ToBeVisibleAsync(DashboardPages.Visible);
        await Expect(Banner(page)).ToHaveCountAsync(0);
        navigations.Should().Be(1, "the page was not reloaded");
    }

    [Theory]
    [MemberData(nameof(Widths))]
    [Trait("Req", "REQ-410")]
    [Trait("Req", "NFR-48")]
    [Trait("Req", "NFR-49")]
    [Trait("Req", "NFR-50")]
    public async Task AtEachWidth_InEachTheme_ThePageHasNoHorizontalScroll_EveryControlIsInView_AndAxeFindsNoViolation(int width)
    {
        await using var host = await BrowserHost.StartAsync();
        var phone = width < 768;
        await using var context = await browser.NewContextAsync(new BrowserNewContextOptions
        {
            ViewportSize = new ViewportSize { Width = width, Height = 800 },
            IsMobile = phone,
            HasTouch = phone,

            // System then differs from Light; and the banner's border stands still, so axe measures the same contrast on every run.
            ColorScheme = ColorScheme.Dark,
            ReducedMotion = ReducedMotion.Reduce,
        });
        var page = await context.NewPageAsync();
        await page.GotoAsync(NotificationsUrl(host));

        foreach (var state in new[] { "nothing published", "no rule published", "published by a holder that left", "held" })
        {
            switch (state)
            {
                case "nothing published":
                    await Expect(page.GetByTestId("notification-rules-empty")).ToBeVisibleAsync(DashboardPages.Visible);
                    await Expect(Banner(page)).ToHaveCountAsync(0);
                    break;
                case "no rule published":
                    await host.PublishRulesAsync([], holdLease: false);
                    await Expect(page.GetByTestId("notification-rules-empty")).ToContainTextAsync("published no notification rule", new LocatorAssertionsToContainTextOptions { Timeout = DashboardPages.Timeout });
                    await Expect(Banner(page)).ToHaveCountAsync(0);
                    break;
                case "published by a holder that left":
                    await host.PublishRulesAsync(NotificationExamples.Rules, holdLease: false);
                    await Expect(page.GetByTestId("notification-rules")).ToBeVisibleAsync(DashboardPages.Visible);
                    await Expect(Banner(page)).ToBeVisibleAsync();
                    break;
                default:
                    await host.PublishRulesAsync(NotificationExamples.Rules, holdLease: true);
                    await Expect(page.GetByTestId("lease")).ToBeVisibleAsync(DashboardPages.Visible);
                    break;
            }

            await ShouldFitAndPassAxeAsync(page, width, state);
        }
    }

    [Fact]
    [Trait("Req", "REQ-410")]
    [Trait("Req", "NFR-50")]
    public async Task ThePage_IsReachedAndReadWithTheKeyboardAlone_WithAVisibleFocusOnEveryControl()
    {
        await using var host = await BrowserHost.StartAsync();
        await host.PublishRulesAsync(NotificationExamples.Rules, holdLease: false);
        await using var context = await browser.NewContextAsync(new BrowserNewContextOptions
        {
            ViewportSize = new ViewportSize { Width = 1440, Height = 900 },
            ReducedMotion = ReducedMotion.Reduce,
        });
        var page = await context.NewPageAsync();
        await page.GotoAsync(host.DashboardUrl.ToString());
        await DashboardPages.LoadedAsync(page, "stream");

        var link = page.GetByRole(AriaRole.Navigation).GetByRole(AriaRole.Link, new LocatorGetByRoleOptions { Name = "Notifications", Exact = true });
        await TabToAsync(page, link);
        await page.Keyboard.PressAsync("Enter");

        await Expect(page).ToHaveURLAsync(new Regex("#/notifications$"));
        await DashboardPages.LoadedAsync(page, "stream");
        await Expect(page.GetByTestId("notification-rules")).ToBeVisibleAsync(DashboardPages.Visible);
        await Expect(link).ToHaveAttributeAsync("aria-current", "page");
        (await page.EvaluateAsync<string>("() => document.activeElement.id")).Should().Be("main", "a new page moves the focus to its content");

        var controls = await ControlsAsync(page, screenReaderOnly: true);
        controls.Select(c => c.Description).Should().OnlyHaveUniqueItems();
        var unfocused = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var control in controls)
        {
            unfocused[control.Description] = await ShotAsync(page, control.Index);
        }

        await page.EvaluateAsync("() => window.scrollTo(0, 0)");
        var reached = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < controls.Count + 10; i++)
        {
            await page.Keyboard.PressAsync("Tab");
            var description = await FocusedAsync(page);
            if (description == "body")
            {
                continue;
            }

            unfocused.Should().ContainKey(description, "Tab stops only at the page's controls");
            (await ShotAsync(page, index: null)).Should().NotEqual(unfocused[description], "{0} looks different with the focus", description);
            reached.Add(description);
        }

        controls.Select(c => c.Description).Should().BeSubsetOf(reached, "Tab reaches every control");
    }

    public static TheoryData<bool> LeaseHeld => [true, false];

    [Theory]
    [MemberData(nameof(LeaseHeld))]
    [Trait("Req", "REQ-409")]
    [Trait("Req", "INV-411")]
    public async Task AnOperatorPressingSendTest_IsToldTheTestIsPendingAndWhoSendsIt_AndTheTestIsListed_AndASecondPressAddsNone(bool leaseHeld)
    {
        await using var host = await BrowserHost.StartAsync();
        await host.PublishRulesAsync(NotificationExamples.Rules, holdLease: leaseHeld);
        await using var context = await browser.NewContextAsync();
        var page = await context.NewPageAsync();
        await page.GotoAsync(NotificationsUrl(host));
        await Expect(page.GetByTestId("recent-deliveries-empty")).ToHaveTextAsync("No notification delivery is stored.", HasText);
        var row = Row(page, "dead-letters");
        var pending = leaseHeld
            ? "Test delivery 1 is pending: the node that holds the notification lease sends it through the rule's channel."
            : "Test delivery 1 is pending, but no node holds the notification lease, so it is sent only once one does.";

        await SendTestButton(row, "dead-letters").ClickAsync();

        await Expect(row.GetByTestId("action-result")).ToHaveTextAsync(pending, HasText);
        await Expect(row.GetByTestId("action-error")).ToHaveTextAsync(string.Empty);
        var listed = page.GetByTestId("recent-deliveries").Locator("tr[data-delivery]");
        await Expect(listed).ToHaveCountAsync(1, HasCount);
        var test = page.GetByTestId("recent-deliveries").Locator("tr[data-delivery='1']");
        await Expect(test).ToHaveAttributeAsync("data-state", "pending");
        await Expect(test).ToHaveAttributeAsync("data-test", "true");
        await Expect(test).ToHaveAttributeAsync("data-delivery-rule", "dead-letters");
        await Expect(test.GetByTestId("delivery-subject")).ToHaveTextAsync("Subject test");
        await Expect(test.GetByTestId("delivery-test")).ToHaveTextAsync("Test");
        await Expect(test.GetByTestId("delivery-state")).ToHaveTextAsync("Pending");
        await Expect(test.GetByTestId("delivery-attempts")).ToHaveTextAsync("No attempt yet");
        await Expect(test.GetByTestId("delivery-next")).ToContainTextAsync("Next attempt at ");
        await Expect(page.GetByTestId("failed-deliveries-empty")).ToHaveTextAsync("No notification delivery has failed.");

        await SendTestButton(row, "dead-letters").ClickAsync();

        await Expect(row.GetByTestId("action-result")).ToHaveTextAsync(pending, HasText);
        await Expect(listed).ToHaveCountAsync(1);
        var stored = (await host.Store.GetLatestNotificationDeliveriesAsync(null, 10, Ct)).Should().ContainSingle().Subject;
        (stored.Rule, stored.IsTest, stored.State).Should().Be(("dead-letters", true, NotificationDeliveryState.Pending));
    }

    [Fact]
    [Trait("Req", "REQ-409")]
    public async Task SendTestForARuleThatIsNoLongerPublished_ShowsTheServersRefusal_AndCreatesNothing()
    {
        await using var host = await BrowserHost.StartAsync();
        await host.PublishRulesAsync(NotificationExamples.Rules, holdLease: true);
        await using var context = await browser.NewContextAsync();
        var page = await context.NewPageAsync();
        await page.GotoAsync(NotificationsUrl(host));
        var row = Row(page, "lost-node");
        await Expect(row).ToHaveCountAsync(1, HasCount);

        // The holder publishes without the rule while the request is on its way, so the server, not the page, refuses it.
        await page.RouteAsync("**/api/notifications/test", async route =>
        {
            await host.PublishRulesAsync([.. NotificationExamples.Rules.Where(r => r.Rule.Name != "lost-node")], holdLease: true);
            await route.ContinueAsync();
        });
        await SendTestButton(row, "lost-node").ClickAsync();

        await Expect(page.GetByTestId("left-error")).ToHaveTextAsync(
            "No published notification rule has this name, so no test was requested. Rule lost-node is no longer published.", HasText);
        await Expect(row).ToHaveCountAsync(0);
        (await host.Store.GetLatestNotificationDeliveriesAsync(null, 10, Ct)).Should().BeEmpty();
    }

    public static TheoryData<string> WithoutOperate => ["a viewer", "a read-only dashboard"];

    [Theory]
    [MemberData(nameof(WithoutOperate))]
    [Trait("Req", "REQ-409")]
    [Trait("Req", "INV-302")]
    [Trait("Req", "INV-301")]
    public async Task WithoutOperate_ThePageListsTheRulesAndDeliveries_OffersNoSendTest_AndSaysWhy(string without)
    {
        var readOnly = without == "a read-only dashboard";
        await using var host = await BrowserHost.StartAsync(dashboard: readOnly ? d => d.ReadOnly() : null);
        await host.PublishRulesAsync(NotificationExamples.Rules, holdLease: false);
        var seeded = await NotificationExamples.SeedDeliveriesAsync(host.Store);
        await using var context = await browser.NewContextAsync();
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

        var page = await context.NewPageAsync();

        await page.GotoAsync(NotificationsUrl(host));

        await Expect(page.Locator("tr[data-rule]")).ToHaveCountAsync(NotificationExamples.Rules.Count, HasCount);
        await Expect(page.GetByTestId("recent-deliveries").Locator("tr[data-delivery]")).ToHaveCountAsync(seeded.Length);
        await Expect(page.GetByTestId("operate-note")).ToHaveTextAsync(
            readOnly ? "The dashboard is read-only, so it offers no actions." : "Actions need operate permission; this session has view permission.",
            HasText);
        await Expect(page.Locator("main").GetByRole(AriaRole.Button)).ToHaveCountAsync(0);
        await Expect(page.GetByTestId("action-result")).ToHaveCountAsync(0);
    }

    [Fact]
    [Trait("Req", "REQ-415")]
    [Trait("Req", "REQ-409")]
    [Trait("Req", "NFR-42")]
    public async Task TheFailedAndRecentDeliveries_AreListedNewestFirst_WithEveryValueWrittenAsText()
    {
        await using var host = await BrowserHost.StartAsync();
        await host.PublishRulesAsync(NotificationExamples.Rules, holdLease: false);
        var seeded = await NotificationExamples.SeedDeliveriesAsync(host.Store);
        await using var context = await browser.NewContextAsync();
        var page = await context.NewPageAsync();

        await page.GotoAsync(NotificationsUrl(host));

        var recent = page.GetByTestId("recent-deliveries");
        var failed = page.GetByTestId("failed-deliveries");
        await Expect(recent.Locator("tr[data-delivery]")).ToHaveCountAsync(seeded.Length, HasCount);
        (await recent.Locator("tr[data-delivery]").EvaluateAllAsync<string[]>("rows => rows.map(r => r.dataset.delivery)"))
            .Should().Equal(seeded.Reverse().Select(d => Text(d.Id)), "newest first");
        (await failed.Locator("tr[data-delivery]").EvaluateAllAsync<string[]>("rows => rows.map(r => r.dataset.delivery)"))
            .Should().Equal(new[] { seeded[3], seeded[1] }.Select(d => Text(d.Id)), "only the failed ones, newest first");
        foreach (var delivery in seeded)
        {
            await ShouldShowAsync(recent, delivery);
        }

        foreach (var delivery in new[] { seeded[3], seeded[1] })
        {
            await ShouldShowAsync(failed, delivery);
        }

        await Expect(page.Locator("tr[data-delivery] img, tr[data-delivery] script")).ToHaveCountAsync(0);
        (await page.EvaluateAsync<bool>("() => window.__bellhopInjected === undefined")).Should().BeTrue("no markup from the store ran");
    }

    [Theory]
    [MemberData(nameof(Widths))]
    [Trait("Req", "REQ-415")]
    [Trait("Req", "REQ-409")]
    [Trait("Req", "NFR-48")]
    [Trait("Req", "NFR-49")]
    [Trait("Req", "NFR-50")]
    public async Task AtEachWidth_InEachTheme_WithBothDeliveryListsFilledAndATestRequested_ThePageFits_AndAxeFindsNoViolation(int width)
    {
        await using var host = await BrowserHost.StartAsync();
        await host.PublishRulesAsync(NotificationExamples.Rules, holdLease: false);
        var seeded = await NotificationExamples.SeedDeliveriesAsync(host.Store);
        await host.PublishRulesAsync(NotificationExamples.Rules, holdLease: true);
        var phone = width < 768;
        await using var context = await browser.NewContextAsync(new BrowserNewContextOptions
        {
            ViewportSize = new ViewportSize { Width = width, Height = 800 },
            IsMobile = phone,
            HasTouch = phone,
            ColorScheme = ColorScheme.Dark,
            ReducedMotion = ReducedMotion.Reduce,
        });
        var page = await context.NewPageAsync();
        await page.GotoAsync(NotificationsUrl(host));
        await Expect(page.GetByTestId("failed-deliveries").Locator("tr[data-delivery]")).ToHaveCountAsync(2, HasCount);
        var row = Row(page, "dead-letters");
        await SendTestButton(row, "dead-letters").ClickAsync();
        await Expect(row.GetByTestId("action-result")).ToContainTextAsync("is pending", ContainsText);
        await Expect(page.GetByTestId("recent-deliveries").Locator("tr[data-delivery]")).ToHaveCountAsync(seeded.Length + 1, HasCount);

        await ShouldFitAndPassAxeAsync(page, width, "both delivery lists filled");
    }

    [Fact]
    [Trait("Req", "REQ-409")]
    [Trait("Req", "NFR-50")]
    public async Task SendTest_IsReachedAndPressedWithTheKeyboardAlone_AndTheFocusStaysOnIt()
    {
        await using var host = await BrowserHost.StartAsync();
        await host.PublishRulesAsync(NotificationExamples.Rules, holdLease: false);
        await NotificationExamples.SeedDeliveriesAsync(host.Store);
        await host.PublishRulesAsync(NotificationExamples.Rules, holdLease: true);
        await using var context = await browser.NewContextAsync(new BrowserNewContextOptions
        {
            ViewportSize = new ViewportSize { Width = 1440, Height = 900 },
            ReducedMotion = ReducedMotion.Reduce,
        });
        var page = await context.NewPageAsync();
        await page.GotoAsync(NotificationsUrl(host));
        var row = Row(page, "mail-backlog");
        var button = SendTestButton(row, "mail-backlog");
        await Expect(button).ToBeVisibleAsync(DashboardPages.Visible);

        await TabToAsync(page, button);
        await page.Keyboard.PressAsync("Enter");

        await Expect(row.GetByTestId("action-result")).ToContainTextAsync("is pending: the node that holds the notification lease sends it", ContainsText);
        (await button.EvaluateAsync<bool>("element => element === document.activeElement")).Should().BeTrue("the button keeps the focus once the action ends");

        var other = Row(page, "retrying-payments");
        await TabToAsync(page, SendTestButton(other, "retrying-payments"));
        await page.Keyboard.PressAsync(" ");

        await Expect(other.GetByTestId("action-result")).ToContainTextAsync("is pending", ContainsText);
        (await host.Store.GetLatestNotificationDeliveriesAsync(null, 10, Ct)).Where(d => d.IsTest && d.State == NotificationDeliveryState.Pending)
            .Select(d => d.Rule).Should().Equal(["retrying-payments", "mail-backlog"]);
    }

    /// <summary>In each theme: no horizontal scroll, no table scrolled sideways, every control inside the viewport, and no axe violation.</summary>
    private static async Task ShouldFitAndPassAxeAsync(IPage page, int width, string state)
    {
        var themes = page.GetByRole(AriaRole.Group, new PageGetByRoleOptions { Name = "Theme" });
        foreach (var (theme, dark) in new[] { ("Light", false), ("Dark", true), ("System", true) })
        {
            var because = $"{state} at {width} px in the {theme} theme";
            await themes.GetByRole(AriaRole.Button, new LocatorGetByRoleOptions { Name = theme, Exact = true }).ClickAsync();
            await (dark ? Expect(page.Locator("html")).ToHaveClassAsync(DarkClass()) : Expect(page.Locator("html")).Not.ToHaveClassAsync(DarkClass()));

            (await page.EvaluateAsync<bool>("() => document.documentElement.scrollWidth <= document.documentElement.clientWidth"))
                .Should().BeTrue("the page has no horizontal scroll: {0}", because);
            (await page.EvaluateAsync<string[]>(_overflowingTables)).Should().BeEmpty("every table fits without scrolling sideways: {0}", because);
            foreach (var control in await ControlsAsync(page))
            {
                var element = page.Locator(_interactive).Nth(control.Index);
                await element.ScrollIntoViewIfNeededAsync();
                var box = (await element.BoundingBoxAsync())!;
                box.X.Should().BeGreaterThanOrEqualTo(0, "{0} starts inside the viewport: {1}", control.Description, because);
                (box.X + box.Width).Should().BeLessThanOrEqualTo(width + 0.5f, "{0} ends inside the viewport: {1}", control.Description, because);
            }

            var result = await page.RunAxe(new AxeRunOptions { RunOnly = new RunOnlyOptions { Type = "tag", Values = AccessibilityBrowserTests.WcagTags } });
            result.Violations.Should().BeEmpty(
                "{0}: {1}",
                because,
                string.Join("; ", result.Violations.Select(v => $"{v.Id} ({v.Impact}): {v.Help} at {string.Join(", ", v.Nodes.Select(n => n.Html))}")));
            result.Passes.Should().NotBeEmpty("the scan checked the page");
        }
    }

    private static LocatorAssertionsToHaveTextOptions HasText => new() { Timeout = DashboardPages.Timeout };

    private static LocatorAssertionsToContainTextOptions ContainsText => new() { Timeout = DashboardPages.Timeout };

    private static LocatorAssertionsToHaveCountOptions HasCount => new() { Timeout = DashboardPages.Timeout };

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static ILocator SendTestButton(ILocator row, string rule) =>
        row.GetByRole(AriaRole.Button, new LocatorGetByRoleOptions { Name = $"Send test {rule}", Exact = true });

    /// <summary>The delivery's row in the list, each value as the store keeps it, written as text.</summary>
    private static async Task ShouldShowAsync(ILocator list, NotificationDelivery delivery)
    {
        var row = list.Locator($"tr[data-delivery='{Text(delivery.Id)}']");
        await Expect(row).ToHaveCountAsync(1);
        var state = delivery.State.ToString().ToLowerInvariant();
        await Expect(row).ToHaveAttributeAsync("data-state", state);
        await Expect(row).ToHaveAttributeAsync("data-test", delivery.IsTest ? "true" : "false");
        await Expect(row).ToHaveAttributeAsync("data-delivery-rule", delivery.Rule);
        await Expect(row.GetByTestId("delivery-rule")).ToHaveTextAsync(delivery.Rule);
        await Expect(row.GetByTestId("delivery-id")).ToHaveTextAsync($"Delivery {Text(delivery.Id)}");
        await Expect(row.GetByTestId("delivery-subject")).ToHaveTextAsync($"Subject {delivery.Subject}");
        await Expect(row.GetByTestId("delivery-test")).ToHaveCountAsync(delivery.IsTest ? 1 : 0);
        await Expect(row.GetByTestId("delivery-digest")).ToHaveCountAsync(delivery.IsDigest ? 1 : 0);
        await Expect(row.GetByTestId("delivery-state")).ToHaveTextAsync(delivery.State.ToString());
        await Expect(row.GetByTestId("delivery-attempts")).ToHaveAttributeAsync("data-attempts", Text(delivery.Attempts));
        await Expect(row.GetByTestId("delivery-attempts")).ToHaveTextAsync(delivery.Attempts switch
        {
            0 => "No attempt yet",
            1 => "1 attempt",
            var n => $"{Text(n)} attempts",
        });
        if (delivery.State == NotificationDeliveryState.Pending)
        {
            await Expect(row.GetByTestId("delivery-next")).ToHaveTextAsync($"Next attempt at {Utc(delivery.NextAttemptAt)}");
        }
        else
        {
            await Expect(row.GetByTestId("delivery-next")).ToHaveCountAsync(0);
        }

        if (delivery.LastError is { } error)
        {
            await Expect(row.GetByTestId("delivery-error")).ToHaveTextAsync(error);
        }
        else
        {
            await Expect(row.GetByTestId("delivery-error")).ToHaveCountAsync(0);
        }

        await Expect(row.GetByTestId("delivery-created")).ToHaveTextAsync($"Created {Utc(delivery.CreatedAt)}");
        await Expect(row.GetByTestId("delivery-updated")).ToHaveTextAsync($"Updated {Utc(delivery.UpdatedAt)}");
        await Expect(row.GetByTestId("delivery-node")).ToHaveTextAsync($"By node {delivery.Node}");
    }

    private static string Text(long number) => number.ToString(CultureInfo.InvariantCulture);

    private static string Utc(DateTimeOffset at) => at.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) + " UTC";

    private static string NotificationsUrl(BrowserHost host) => host.DashboardUrl + "#/notifications";

    private static ILocator Banner(IPage page) => page.GetByTestId("no-lease-banner");

    private static ILocator Row(IPage page, string rule) => page.Locator($"tr[data-rule='{rule}']");

    private static async Task ShouldListAsync(
        IPage page, string rule, string origin, string originText, bool overrides, string[] trigger, string channel, string cooldown, string cooldownText)
    {
        var row = Row(page, rule);
        await Expect(row).ToHaveCountAsync(1);
        await Expect(row).ToHaveAttributeAsync("data-origin", origin);
        await Expect(row).ToHaveAttributeAsync("data-overrides", overrides ? "true" : "false");
        await Expect(row.GetByTestId("rule-origin")).ToHaveTextAsync(originText);
        await Expect(row.GetByTestId("rule-overrides")).ToHaveCountAsync(overrides ? 1 : 0);
        (await row.Locator("[data-testid=rule-trigger], [data-testid=rule-setting]").AllInnerTextsAsync())
            .Should().Equal(trigger, "{0} shows its trigger and the settings it reads", rule);
        await Expect(row.GetByTestId("rule-channel")).ToHaveTextAsync(channel);
        await Expect(row.GetByTestId("rule-cooldown")).ToHaveAttributeAsync("data-cooldown", cooldown);
        await Expect(row.GetByTestId("rule-cooldown")).ToHaveTextAsync("Cooldown " + cooldownText);
    }

    private static async Task TabToAsync(IPage page, ILocator target)
    {
        for (var i = 0; i < 50; i++)
        {
            if (await target.EvaluateAsync<bool>("element => element === document.activeElement"))
            {
                return;
            }

            await page.Keyboard.PressAsync("Tab");
        }

        throw new InvalidOperationException($"Tab did not reach {target} on {page.Url}.");
    }

    /// <summary>
    /// The page's rendered, enabled controls in document order; those only for screen readers, such as the skip link,
    /// with <paramref name="screenReaderOnly"/>.
    /// </summary>
    private static async Task<IReadOnlyList<(int Index, string Description)>> ControlsAsync(IPage page, bool screenReaderOnly = false)
    {
        var json = await page.EvaluateAsync<JsonElement>(
            $$"""
            ([selector, screenReaderOnly]) => [...document.querySelectorAll(selector)].map((element, index) => {
                const rect = element.getBoundingClientRect();
                return {
                    index,
                    description: {{_describeElement}},
                    shown: rect.width > 0 && rect.height > 0 && getComputedStyle(element).visibility !== 'hidden'
                        && (screenReaderOnly || !element.classList.contains('sr-only')) && !element.matches(':disabled'),
                };
            })
            """,
            new object[] { _interactive, screenReaderOnly });
        return [.. json.EnumerateArray()
            .Where(e => e.GetProperty("shown").GetBoolean())
            .Select(e => (e.GetProperty("index").GetInt32(), e.GetProperty("description").GetString()!))];
    }

    private static Task<string> FocusedAsync(IPage page) => page.EvaluateAsync<string>(
        $$"""
        () => {
            const element = document.activeElement;
            return !element || element === document.body ? 'body' : {{_describeElement}};
        }
        """);

    /// <summary>
    /// A control and the few pixels around it, where a focus ring is drawn, scrolled to the middle of the viewport with
    /// animations stopped: the control at <paramref name="index"/> among the page's operable elements, or the focused one.
    /// </summary>
    private static async Task<byte[]> ShotAsync(IPage page, int? index)
    {
        var rect = await page.EvaluateAsync<JsonElement>(
            """
            ([selector, index]) => {
                const element = index === null ? document.activeElement : document.querySelectorAll(selector)[index];
                element.scrollIntoView({ block: 'center', inline: 'center' });
                const r = element.getBoundingClientRect();
                return { x: r.x, y: r.y, width: r.width, height: r.height, viewportWidth: innerWidth, viewportHeight: innerHeight };
            }
            """,
            new object?[] { _interactive, index });
        const float Margin = 6;
        var x = Math.Max(0, rect.GetProperty("x").GetSingle() - Margin);
        var y = Math.Max(0, rect.GetProperty("y").GetSingle() - Margin);
        var right = Math.Min(rect.GetProperty("viewportWidth").GetSingle(), rect.GetProperty("x").GetSingle() + rect.GetProperty("width").GetSingle() + Margin);
        var bottom = Math.Min(rect.GetProperty("viewportHeight").GetSingle(), rect.GetProperty("y").GetSingle() + rect.GetProperty("height").GetSingle() + Margin);
        return await page.ScreenshotAsync(new PageScreenshotOptions
        {
            Clip = new Clip { X = x, Y = y, Width = Math.Max(1, right - x), Height = Math.Max(1, bottom - y) },
            Animations = ScreenshotAnimations.Disabled,
            Caret = ScreenshotCaret.Hide,
        });
    }

    [GeneratedRegex(@"(^|\s)dark(\s|$)")]
    private static partial Regex DarkClass();

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhiteSpace();
}
