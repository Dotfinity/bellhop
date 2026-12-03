using System.Text.RegularExpressions;
using Bellhop.Jobs;
using Bellhop.Nodes;
using Bellhop.Notifications;
using Bellhop.Scheduling;
using Bellhop.Storage;
using Bellhop.Tests.TestSupport;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Bellhop.Dashboard.Tests.Browser;

/// <summary>
/// The dashboard's pages as a browser sees them: every page the shell links to, found through its navigation, so the
/// pages later stories add join every browser test, and a job's detail page reached from the jobs list; and what a test
/// waits for on a page.
/// </summary>
internal static partial class DashboardPages
{
    /// <summary>How long a wait in the browser lasts before the test fails: well past the 2 s polling interval.</summary>
    public const float Timeout = 15_000;

    /// <summary>What each page renders once its own data has arrived; see <see cref="LoadedAsync"/>.</summary>
    private const string Ready =
        "[data-state=enqueued] [data-count], [data-testid=job-detail], [data-testid=recurring-list], [data-testid=recurring-empty], " +
        "[data-testid=dead-letters] [data-testid=jobs-table], [data-testid=dead-letters] [data-testid=jobs-empty], " +
        "[data-testid=notification-rules], [data-testid=notification-rules-empty], [data-testid=nodes-table], [data-testid=nodes-empty], " +
        "[data-testid=occurrences][data-loaded=true], " +
        "[data-testid=tags-table], [data-testid=tags-empty], [data-testid=throttles-table], [data-testid=throttles-empty], " +
        "[data-testid=launch][data-loaded=true] ~ [data-testid=launches] :is([data-testid=launches-table], [data-testid=launches-empty])";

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

    /// <summary>
    /// The pages every dashboard-wide check covers, as absolute URLs: each page the shell's navigation links to from
    /// <paramref name="entry"/>, the detail page of the host's <see cref="BrowserHost.FamilyAsync"/> job, as its
    /// row in the jobs list links to it, and the page of the examples' recurring job with its
    /// <see cref="BrowserHost.RecurringHistoryAsync"/>, as its name on the recurring page links to it. The host's
    /// <see cref="BrowserHost.ExamplesAsync"/> are stored first, so the operate pages are checked with their actions
    /// showing.
    /// </summary>
    public static async Task<IReadOnlyList<string>> CheckedAsync(IBrowserContext context, BrowserHost host, Uri entry)
    {
        var family = await host.FamilyAsync();
        await host.ExamplesAsync();
        var recurringJob = await host.RecurringHistoryAsync();
        var pages = (await DiscoverAsync(context, entry)).ToList();
        var jobs = pages.Should().ContainSingle(url => new Uri(url).Fragment == "#/jobs", "the shell links to the jobs list").Subject;
        var page = await context.NewPageAsync();
        try
        {
            await page.GotoAsync(jobs);
            var link = page.Locator($"tr[data-job-id='{family.Job.Value}'] a");
            await Expect(link).ToBeVisibleAsync(Visible);

            // The family job's progress, so every check of the jobs list covers a row's bar as well as a row without one.
            await Expect(page.Locator($"tr[data-job-id='{family.Job.Value}'] [data-testid=jobs-progress-bar]")).ToBeVisibleAsync();
            await Expect(page.GetByTestId("jobs-progress").GetByText("None", new LocatorGetByTextOptions { Exact = true }).First).ToBeVisibleAsync();
            pages.Add(await link.EvaluateAsync<string>("a => a.href"));

            await page.GotoAsync(pages.Should().ContainSingle(url => new Uri(url).Fragment == "#/recurring", "the shell links to the recurring jobs").Subject);
            var recurringLink = page.Locator($"[data-recurring='{recurringJob}'] [data-testid=recurring-job-link]");
            await Expect(recurringLink).ToBeVisibleAsync(Visible);
            pages.Add(await recurringLink.EvaluateAsync<string>("a => a.href"));
            return pages;
        }
        finally
        {
            await page.CloseAsync();
        }
    }

    /// <summary>A job's detail page, which carries the job's id in data-job-id once it has rendered.</summary>
    public static ILocator Detail(IPage page) => page.GetByTestId("job-detail");

    /// <summary>The last state change of a job's timeline.</summary>
    public static ILocator LastChange(IPage page) => page.GetByTestId("job-timeline").Locator("li").Last;

    /// <summary>
    /// Changes what the open page shows, through the store, and returns the wait until the page shows it: on a job's
    /// detail page that job is claimed, which adds a change to its timeline; on the dead letters page a job is
    /// dead-lettered, which its list and count show; on the recurring page a recurring job is added and a job enqueued,
    /// since the page re-reads when the overview changes and a recurring job alone does not change it; on the
    /// notifications page a rule is published, which it lists, and a job enqueued, so the stream carries an update too;
    /// on the nodes page a worker node sends a heartbeat and writes a sample with jobs in flight, which its row shows; on the launch page, which reads
    /// its recent launches on entry and after a launch only, a job is launched from the page, which enqueues it, and its
    /// launch is listed; on a recurring job's page an occurrence of it starts, which enqueues its job, and the page lists
    /// it; on the tags page, which reads on entry, after an action and on Refresh only, a job is enqueued with a new tag,
    /// so the stream carries an update, and Refresh is selected, which lists it; on the throttles page a new key gets a
    /// Max and a job is enqueued, so the page reads again and lists the key; on any other page a job is enqueued, which
    /// its counts show (on the queues page, the total of the depths).
    /// </summary>
    public static async Task<Func<Task>> ChangeAsync(IPage page, BrowserHost host)
    {
        if (await Occurrences(page).CountAsync() > 0)
        {
            var ct = TestContext.Current.CancellationToken;
            var name = await page.GetByTestId("recurring-job-name").InnerTextAsync();
            var job = (await host.Store.GetRecurringJobsAsync(ct)).Single(j => j.Name == name);
            var started = await host.Store.CreateOccurrenceAsync(
                new NewOccurrence(name, new NewJob(job.JobName, job.Payload ?? "{}", "default", maxAttempts: 1), OverlapPolicy.Allow), "node-live", ct);
            var id = started.Occurrence.Id.ToString(System.Globalization.CultureInfo.InvariantCulture);
            return () => Expect(page.Locator($"tr[data-occurrence='{id}']")).ToBeVisibleAsync(Visible);
        }

        if (await DeadLetters(page).CountAsync() > 0)
        {
            var dead = await host.InStateAsync(JobState.DeadLettered);
            return async () =>
            {
                await Expect(DeadLetters(page).Locator($"tr[data-job-id='{dead.Value}']")).ToBeVisibleAsync(Visible);
                await ShowsAsync(page, host.Store, JobState.DeadLettered);
            };
        }

        if (await RecurringJobs(page).CountAsync() > 0)
        {
            var name = $"live-{Guid.NewGuid():N}";
            await host.Recurring.AddAsync(name, "0 * * * *", new SendWelcomeEmail("live@example.com"), ct: TestContext.Current.CancellationToken);
            await host.InStateAsync(JobState.Enqueued);
            return () => Expect(page.Locator($"[data-recurring='{name}']")).ToBeVisibleAsync(Visible);
        }

        if (await NotificationRules(page).CountAsync() > 0)
        {
            var rule = new NotificationRule
            {
                Name = $"live-{Guid.NewGuid():N}",
                Trigger = NotificationTrigger.NodeLost,
                Channel = "pager",
            };
            await host.PublishRulesAsync([.. NotificationExamples.Rules, new PublishedNotificationRule(rule, NotificationRuleOrigin.Code, OverridesConfiguration: false)], holdLease: false);
            await host.InStateAsync(JobState.Enqueued);
            return () => Expect(page.Locator($"[data-rule='{rule.Name}']")).ToBeVisibleAsync(Visible);
        }

        if (await Nodes(page).CountAsync() > 0)
        {
            // A worker's record first: the page lists the nodes of the store's node records.
            var node = $"live-{Guid.NewGuid():N}";
            await host.Store.RecordHeartbeatAsync(new NodeHeartbeat(node, []), TestContext.Current.CancellationToken);
            await host.Store.WriteNodeSampleAsync(
                new NodeSample { Node = node, TakenAt = host.Clock.GetUtcNow(), Cpu = 0.5, WorkingSet = 1 << 20, GcHeap = 1 << 19, ThreadPoolQueue = 0, InFlight = 3 },
                TestContext.Current.CancellationToken);
            return () => Expect(Figure(page, node, "in-flight")).ToHaveAttributeAsync("data-value", "3", Attribute);
        }

        if (await Launch(page).CountAsync() > 0)
        {
            var rows = page.GetByTestId("launches-table").Locator("tbody tr");
            var listed = await rows.CountAsync();
            var submit = page.GetByTestId("launch-submit");
            await Expect(submit).Not.ToHaveAttributeAsync("aria-disabled", "true", Attribute);
            await submit.ClickAsync();
            return async () =>
            {
                await Expect(page.GetByTestId("launch-result")).ToBeVisibleAsync(Visible);
                await Expect(rows).ToHaveCountAsync(listed + 1, new LocatorAssertionsToHaveCountOptions { Timeout = Timeout });
            };
        }

        if (await Tags(page).CountAsync() > 0)
        {
            var tag = $"live-{Guid.NewGuid():N}";
            await host.Store.CreateJobAsync(new NewJob("PlainJob", "{}", "default", tags: [tag]), "node-live", TestContext.Current.CancellationToken);
            await host.InStateAsync(JobState.Enqueued);
            return async () =>
            {
                await page.GetByTestId("tags-refresh").ClickAsync();
                await Expect(page.Locator($"tr[data-tag='{tag}']")).ToBeVisibleAsync(Visible);
            };
        }

        if (await Throttles(page).CountAsync() > 0)
        {
            var key = $"live-{Guid.NewGuid():N}";
            (await host.Store.SetConcurrencyKeyMaxAsync(key, 2, TestContext.Current.CancellationToken)).Should().BeTrue();
            await host.InStateAsync(JobState.Enqueued);
            return () => Expect(page.Locator($"tr[data-throttle-key='{key}']")).ToBeVisibleAsync(Visible);
        }

        if (await Detail(page).CountAsync() > 0)
        {
            var id = new JobId((await Detail(page).GetAttributeAsync("data-job-id"))!);
            (await host.Store.ClaimJobByIdAsync(id, "node-live", TimeSpan.FromMinutes(1), TestContext.Current.CancellationToken))
                .Outcome.Should().Be(JobClaimByIdOutcome.Claimed, "the job of {0} is enqueued", page.Url);
            return async () =>
            {
                await Expect(LastChange(page)).ToHaveAttributeAsync("data-reason", "claimed", Attribute);
                await Expect(LastChange(page)).ToHaveAttributeAsync("data-to", "processing", Attribute);
            };
        }

        await host.InStateAsync(JobState.Enqueued);
        return () => ShowsAsync(page, host.Store, JobState.Enqueued);
    }

    /// <summary>The page's shell, which reports how it gets its updates in data-transport.</summary>
    public static ILocator Shell(IPage page) => page.Locator("[data-transport]");

    /// <summary>The count a state's card shows, in its data-count.</summary>
    public static ILocator Count(IPage page, string state) => page.Locator($"[data-state={state}] [data-count]");

    public static ILocator Banner(IPage page) => page.GetByTestId("no-worker-banner");

    /// <summary>The dead letters page's list, which holds its table or the note that no job matches.</summary>
    public static ILocator DeadLetters(IPage page) => page.GetByTestId("dead-letters");

    /// <summary>The notifications page's rules, or its note that none is published.</summary>
    public static ILocator NotificationRules(IPage page) =>
        page.Locator("[data-testid=notification-rules], [data-testid=notification-rules-empty]");

    /// <summary>The nodes page's table, or its note that no node is listed.</summary>
    public static ILocator Nodes(IPage page) => page.Locator("[data-testid=nodes-table], [data-testid=nodes-empty]");

    /// <summary>A latest figure of a node's row on the nodes page, its value in data-value.</summary>
    public static ILocator Figure(IPage page, string node, string figure) => page.Locator($"tr[data-node='{node}'] [data-figure={figure}]");

    /// <summary>The launch page's form, which says in data-loaded whether its job types have arrived.</summary>
    public static ILocator Launch(IPage page) => page.GetByTestId("launch");

    /// <summary>A recurring job's page's list of its occurrences, with its table or its note that there is none.</summary>
    public static ILocator Occurrences(IPage page) => page.GetByTestId("occurrences");

    /// <summary>The tags page's table, or its note that no stored job carries a tag.</summary>
    public static ILocator Tags(IPage page) => page.Locator("[data-testid=tags-table], [data-testid=tags-empty]");

    /// <summary>The throttles page's table, or its note that no key is listed.</summary>
    public static ILocator Throttles(IPage page) => page.Locator("[data-testid=throttles-table], [data-testid=throttles-empty]");

    /// <summary>The recurring page's list of jobs, or its note that none is stored.</summary>
    public static ILocator RecurringJobs(IPage page) => page.Locator("[data-testid=recurring-list], [data-testid=recurring-empty]");

    /// <summary>
    /// Waits until the shell reports <paramref name="transport"/> and the page's own data has rendered: the enqueued
    /// count of the overview, the jobs list and the queues page, a job's detail, the recurring jobs (or the note that
    /// there are none), the dead letters' table (or the note that none matches), the notification rules (or the note
    /// that none is published), the nodes (or the note that none is listed), the tags or the throttle keys (or the note
    /// that there are none), the launch page's job types and its recent launches (or the note that there are none), or a
    /// recurring job's occurrences (or the note that there are none).
    /// </summary>
    public static async Task LoadedAsync(IPage page, string transport)
    {
        await Expect(Shell(page)).ToHaveAttributeAsync("data-transport", transport, Attribute);
        await Expect(page.Locator(Ready).First).ToBeVisibleAsync(Visible);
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

    /// <summary>Whether a URL is a read of the jobs list or of a job's detail, under any prefix.</summary>
    public static bool IsJobsRead(string url) => JobsUrl().IsMatch(url);

    /// <summary>Whether a URL is a job's event stream, under any prefix.</summary>
    public static bool IsJobEvents(string url) => JobEventsUrl().IsMatch(url);

    /// <summary>Whether a URL is the nodes page's event stream, under any prefix.</summary>
    public static bool IsNodeEvents(string url) => NodeEventsUrl().IsMatch(url);

    [GeneratedRegex(@"/api/events(\?|$)")]
    private static partial Regex EventsUrl();

    [GeneratedRegex(@"/api/jobs/[^/?]+/events(\?|$)")]
    private static partial Regex JobEventsUrl();

    [GeneratedRegex(@"/api/nodes/events(\?|$)")]
    private static partial Regex NodeEventsUrl();

    [GeneratedRegex(@"/api/overview(\?|$)")]
    private static partial Regex OverviewUrl();

    [GeneratedRegex(@"/api/jobs(/[^/?]+)?(\?|$)")]
    private static partial Regex JobsUrl();
}
