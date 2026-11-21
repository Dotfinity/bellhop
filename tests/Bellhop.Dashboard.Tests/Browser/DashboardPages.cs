using System.Text.RegularExpressions;
using Bellhop.Jobs;
using Bellhop.Storage;
using Bellhop.Tests.TestSupport;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Bellhop.Dashboard.Tests.Browser;

/// <summary>
/// The dashboard's pages as a browser sees them: every page the shell links to, found through its navigation, so the
/// pages later stories add join every browser test; and what a test waits for on a page.
/// </summary>
internal static partial class DashboardPages
{
    /// <summary>How long a wait in the browser lasts before the test fails: well past the 2 s polling interval.</summary>
    public const float Timeout = 15_000;

    public static LocatorAssertionsToBeVisibleOptions Visible { get; } = new() { Timeout = Timeout };

    public static LocatorAssertionsToHaveAttributeOptions Attribute { get; } = new() { Timeout = Timeout };

    /// <summary>Every page the shell's navigation links to from <paramref name="entry"/>, as absolute URLs.</summary>
    public static async Task<IReadOnlyList<string>> DiscoverAsync(IBrowserContext context, Uri entry)
    {
        var page = await context.NewPageAsync();
        try
        {
            await page.GotoAsync(entry.ToString());
            await Expect(page.Locator("nav a").First).ToBeVisibleAsync(Visible);
            var links = await page.EvalOnSelectorAllAsync<string[]>("nav a", "links => links.map(a => a.href)");
            links.Should().NotBeEmpty("the shell links to its pages");
            return [.. links.Distinct(StringComparer.Ordinal)];
        }
        finally
        {
            await page.CloseAsync();
        }
    }

    /// <summary>The page's shell, which reports how it gets its updates in data-transport.</summary>
    public static ILocator Shell(IPage page) => page.Locator("[data-transport]");

    /// <summary>The count a state's card shows, in its data-count.</summary>
    public static ILocator Count(IPage page, string state) => page.Locator($"[data-state={state}] [data-count]");

    public static ILocator Banner(IPage page) => page.GetByTestId("no-worker-banner");

    /// <summary>Waits until the shell reports <paramref name="transport"/> and the counts have rendered.</summary>
    public static async Task LoadedAsync(IPage page, string transport)
    {
        await Expect(Shell(page)).ToHaveAttributeAsync("data-transport", transport, Attribute);
        await Expect(Count(page, "enqueued")).ToBeVisibleAsync(Visible);
    }

    /// <summary>Waits until the page shows the store's own count of <paramref name="state"/>.</summary>
    public static Task ShowsAsync(IPage page, InMemoryJobStore store, JobState state)
    {
        var name = Name(state);
        return Expect(Count(page, name)).ToHaveAttributeAsync("data-count", MemoryJobs.CountByState(store)[state].ToString(System.Globalization.CultureInfo.InvariantCulture), Attribute);
    }

    /// <summary>A state's name in the JSON API and the page: the state's name in camel case.</summary>
    public static string Name(JobState state) => char.ToLowerInvariant(state.ToString()[0]) + state.ToString()[1..];

    /// <summary>Whether a URL is the dashboard's event stream or its overview read, under any prefix.</summary>
    public static bool IsEvents(string url) => EventsUrl().IsMatch(url);

    public static bool IsOverview(string url) => OverviewUrl().IsMatch(url);

    [GeneratedRegex(@"/api/events(\?|$)")]
    private static partial Regex EventsUrl();

    [GeneratedRegex(@"/api/overview(\?|$)")]
    private static partial Regex OverviewUrl();
}
