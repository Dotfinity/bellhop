using System.Text.Json;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Bellhop.Acceptance.Tests.TestSupport;

/// <summary>The dashboard's pages as the acceptance run's browser sees them, and what a check does on a page.</summary>
internal static class DashboardBrowser
{
    /// <summary>What a page can be operated with: every link, button, form field and focusable element.</summary>
    public const string Interactive = "a[href], button, input, select, textarea, [tabindex]:not([tabindex='-1'])";

    /// <summary>How long a wait in the browser lasts: well past the dashboard's 2 s polling interval.</summary>
    public const float Timeout = 15_000;

    /// <summary>
    /// What each page renders once its own data has arrived, as the dashboard's browser tests wait for it, and the API keys
    /// page's list, or its note that there is none or that the dashboard takes no keys.
    /// </summary>
    private const string _ready =
        "[data-state=enqueued] [data-count], [data-testid=job-detail], [data-testid=recurring-list], [data-testid=recurring-empty], " +
        "[data-testid=dead-letters] [data-testid=jobs-table], [data-testid=dead-letters] [data-testid=jobs-empty], " +
        "[data-testid=notification-rules], [data-testid=notification-rules-empty], [data-testid=nodes-table], [data-testid=nodes-empty], " +
        "[data-testid=occurrences][data-loaded=true], " +
        "[data-testid=tags-table], [data-testid=tags-empty], [data-testid=throttles-table], [data-testid=throttles-empty], " +
        "[data-testid=launch][data-loaded=true] ~ [data-testid=launches] :is([data-testid=launches-table], [data-testid=launches-empty]), " +
        "[data-testid=api-keys-table], [data-testid=api-keys-empty], [data-testid=api-keys-off]";

    /// <summary>The pages the full dashboard's navigation always links to, as fragments; API keys is linked where it takes keys.</summary>
    public static readonly IReadOnlyList<string> LinkedPages =
        ["#/", "#/jobs", "#/recurring", "#/dead-letters", "#/tags", "#/queues", "#/throttles", "#/nodes", "#/notifications", "#/launch"];

    public static LocatorAssertionsToBeVisibleOptions Visible { get; } = new() { Timeout = Timeout };

    /// <summary>
    /// Every page the shell's navigation links to, then the pages of <paramref name="details"/>, fragments such as
    /// <c>jobs/&lt;id&gt;</c> for a job's page or <c>recurring/&lt;name&gt;</c> for a recurring job's.
    /// </summary>
    public static async Task<IReadOnlyList<string>> PagesAsync(IBrowserContext context, Uri dashboard, params string[] details)
    {
        var page = await OpenAsync(context, dashboard.ToString());
        try
        {
            var links = await page.EvalOnSelectorAllAsync<string[]>("nav a", "links => links.map(a => a.href)");
            links.Select(l => new Uri(l).Fragment is { Length: > 0 } fragment ? fragment : "#/").Should().Contain(LinkedPages, "the shell links to every page of the full dashboard");
            return [.. links.Distinct(StringComparer.Ordinal), .. details.Select(d => dashboard + "#/" + d)];
        }
        finally
        {
            await page.CloseAsync();
        }
    }

    /// <summary>Opens <paramref name="url"/> in a new page and waits until the page shows its live data.</summary>
    public static async Task<IPage> OpenAsync(IBrowserContext context, string url)
    {
        var page = await context.NewPageAsync();
        await page.GotoAsync(url);
        await LoadedAsync(page);
        return page;
    }

    public static async Task LoadedAsync(IPage page)
    {
        await Expect(page.Locator("[data-transport]")).ToHaveAttributeAsync("data-transport", "stream", new LocatorAssertionsToHaveAttributeOptions { Timeout = Timeout });
        await Expect(page.Locator(_ready).First).ToBeVisibleAsync(Visible);
    }

    public static ILocator Banner(IPage page) => page.GetByTestId("no-worker-banner");

    /// <summary>
    /// The page's operable elements that are rendered, in document order, each described by its tag, id and name.
    /// </summary>
    public static async Task<IReadOnlyList<Control>> ControlsAsync(IPage page)
    {
        var json = await page.EvaluateAsync<JsonElement>(
            $$"""
            selector => [...document.querySelectorAll(selector)].map((element, index) => {
                const rect = element.getBoundingClientRect();
                const style = getComputedStyle(element);
                return {
                    index,
                    description: {{_describeElement}},
                    rendered: rect.width > 0 && rect.height > 0 && style.visibility !== 'hidden',
                    screenReaderOnly: element.classList.contains('sr-only'),
                    disabled: element.matches(':disabled'),
                };
            })
            """,
            Interactive);
        return [.. json.EnumerateArray()
            .Where(e => e.GetProperty("rendered").GetBoolean())
            .Select(e => new Control(
                e.GetProperty("index").GetInt32(),
                e.GetProperty("description").GetString()!,
                e.GetProperty("screenReaderOnly").GetBoolean(),
                e.GetProperty("disabled").GetBoolean()))];
    }

    /// <summary>The element <paramref name="control"/> describes.</summary>
    public static ILocator Locate(IPage page, Control control) => page.Locator(Interactive).Nth(control.Index);

    /// <summary>
    /// Presses Tab until <paramref name="target"/> has the focus, as a keyboard user reaches it, and fails when it is not
    /// reached within <paramref name="presses"/>.
    /// </summary>
    public static async Task TabToAsync(IPage page, ILocator target, int presses = 200)
    {
        for (var i = 0; i < presses; i++)
        {
            if (await target.EvaluateAsync<bool>("element => element === document.activeElement"))
            {
                return;
            }

            await page.Keyboard.PressAsync("Tab");
        }

        throw new InvalidOperationException($"Tab did not reach {target} within {presses} presses on {page.Url}.");
    }

    /// <summary>The focused element, described as <see cref="ControlsAsync"/> describes it, or "body".</summary>
    public static Task<string> FocusedAsync(IPage page) => page.EvaluateAsync<string>(
        $$"""
        () => {
            const element = document.activeElement;
            return !element || element === document.body ? 'body' : {{_describeElement}};
        }
        """);

    /// <summary>
    /// What the user sees of a control and the few pixels around it, where a focus ring is drawn: the control scrolled
    /// to the middle of the viewport, with animations stopped and the text caret hidden. A control without the focus and
    /// with it must look different, whatever draws the difference: the dashboard's ring or the browser's own highlight.
    /// </summary>
    /// <param name="control">The control's place among the page's operable elements, or null for the focused element.</param>
    public static async Task<byte[]> ShotAsync(IPage page, Control? control)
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
            new object?[] { Interactive, control?.Index });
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

    // A JavaScript expression over `element`: its tag, its id when it has one, and its accessible name or text.
    private const string _describeElement =
        "`${element.tagName.toLowerCase()}${element.id ? '#' + element.id : ''} \"${(element.getAttribute('aria-label') || element.innerText || element.getAttribute('name') || '').trim().replace(/\\s+/g, ' ').slice(0, 60)}\"`";
}
