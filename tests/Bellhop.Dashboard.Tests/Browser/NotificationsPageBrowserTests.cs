using System.Text.Json;
using System.Text.RegularExpressions;
using Deque.AxeCore.Commons;
using Deque.AxeCore.Playwright;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Bellhop.Dashboard.Tests.Browser;

/// <summary>
/// The notifications page in a browser: the warning while no node holds the notification lease, the rules its holder
/// published with their settings, origin and cooldown, kept live without a reload; at every width, in every theme and
/// with the keyboard alone.
/// </summary>
public sealed partial class NotificationsPageBrowserTests(BrowserFixture browser)
{
    private const string NoLeaseTitle =
        "No node with the alerts registration holds the notification lease, so no notification rule is evaluated.";

    /// <summary>What can be operated on a page: every link, button, form field and focusable element.</summary>
    private const string Interactive = "a[href], button, input, select, textarea, [tabindex]:not([tabindex='-1'])";

    // A JavaScript expression over `element`: its tag, its id when it has one, and its accessible name or text.
    private const string DescribeElement =
        "`${element.tagName.toLowerCase()}${element.id ? '#' + element.id : ''} \"${(element.getAttribute('aria-label') || element.innerText || element.getAttribute('name') || '').trim().replace(/\\s+/g, ' ').slice(0, 60)}\"`";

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
        await Expect(page.Locator("main").GetByRole(AriaRole.Button)).ToHaveCountAsync(0);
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
        await Expect(Banner(page).Locator("[data-slot=alert-title]")).ToHaveTextAsync(NoLeaseTitle);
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

            var themes = page.GetByRole(AriaRole.Group, new PageGetByRoleOptions { Name = "Theme" });
            foreach (var (theme, dark) in new[] { ("Light", false), ("Dark", true), ("System", true) })
            {
                var because = $"{state} at {width} px in the {theme} theme";
                await themes.GetByRole(AriaRole.Button, new LocatorGetByRoleOptions { Name = theme, Exact = true }).ClickAsync();
                await (dark ? Expect(page.Locator("html")).ToHaveClassAsync(DarkClass()) : Expect(page.Locator("html")).Not.ToHaveClassAsync(DarkClass()));

                (await page.EvaluateAsync<bool>("() => document.documentElement.scrollWidth <= document.documentElement.clientWidth"))
                    .Should().BeTrue("the page has no horizontal scroll: {0}", because);
                (await page.EvaluateAsync<bool>("() => [...document.querySelectorAll('[data-slot=table-container]')].every(t => t.scrollWidth <= t.clientWidth)"))
                    .Should().BeTrue("the rules fit without scrolling the table sideways: {0}", because);
                foreach (var control in await ControlsAsync(page))
                {
                    var element = page.Locator(Interactive).Nth(control.Index);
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
                    description: {{DescribeElement}},
                    shown: rect.width > 0 && rect.height > 0 && getComputedStyle(element).visibility !== 'hidden'
                        && (screenReaderOnly || !element.classList.contains('sr-only')) && !element.matches(':disabled'),
                };
            })
            """,
            new object[] { Interactive, screenReaderOnly });
        return [.. json.EnumerateArray()
            .Where(e => e.GetProperty("shown").GetBoolean())
            .Select(e => (e.GetProperty("index").GetInt32(), e.GetProperty("description").GetString()!))];
    }

    private static Task<string> FocusedAsync(IPage page) => page.EvaluateAsync<string>(
        $$"""
        () => {
            const element = document.activeElement;
            return !element || element === document.body ? 'body' : {{DescribeElement}};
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
            new object?[] { Interactive, index });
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
}
