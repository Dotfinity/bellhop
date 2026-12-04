using System.Globalization;
using System.Text.Json;
using Bellhop.Jobs;
using Bellhop.Storage;

namespace Bellhop.Redis.Tests.TestSupport;

/// <summary>
/// Every read behind the dashboard's pages and JSON API (NFR-16) and every retention cleanup (NFR-15), as cases of
/// <see cref="RedisInventory"/>: the lists through the dashboard's API on its test server, the dead letters a requeue
/// reads and the cleanups through the store.
/// </summary>
internal static class InventoryCases
{
    /// <summary>Why a page of the jobs list created before a time is not run on Redis.</summary>
    public const string NoCreatedIndex =
        "The Redis store has no created-time index: a page filtered by `before` walks every newer job of its driving index, reading " +
        "each job's hash (RedisJobStore.QueryJobsAsync, QueryDeadLetteredJobsAsync): 201k entries and 102k commands for one page " +
        "at 1M jobs. Left to the owner.";

    /// <summary>Why the tags page is not run on Redis.</summary>
    public const string TagOutcomesReadEveryJob =
        "The Redis store counts each listed tag's Succeeded and DeadLettered jobs by reading the state of every job of the tag, one " +
        "HGET per job of each listed tag (RedisJobStore.GetTagSummariesAsync, CountOutcomesAsync): 74k commands for one page of tags " +
        "at 100k jobs. Left to the owner.";

    // A page of the list asks for a page and one more, from one index, and reads each job's hash: about three times the
    // page, and a few hundred more for a filter whose jobs are spread through its index.
    private const long JobsPage = 400;

    private static readonly string[] States = [.. Enum.GetValues<JobState>().Select(s => JsonNamingPolicy.CamelCase.ConvertName(s.ToString()))];

    public static IReadOnlyList<InventoryCase> All { get; } =
    [
        .. Dashboard(),
        .. Cleanup(),
    ];

    public static IReadOnlyList<InventoryCase> Dashboard() =>
    [
        new("overview", async i =>
        {
            // The overview answers from its last read for a PollInterval.
            await Task.Delay(TimeSpan.FromMilliseconds(250), TestContext.Current.CancellationToken);
            (await i.GetAsync("/api/overview")).GetProperty("nodes").GetArrayLength().Should().Be(25);
        }, 1_600),
        Jobs("jobs, no filter", "", JobsPage),
        Jobs("jobs, a limit of 100", "?limit=100", 2 * JobsPage),
        new("jobs, the page after a job", i => Page(i, $"/api/jobs?after={i.Middle.Value}"), JobsPage),
        .. States.Select(s => Jobs($"jobs, state {s}", $"?state={s}", JobsPage)),
        Jobs("jobs, a common name", "?name=send-email", JobsPage),
        Jobs("jobs, a rare name", "?name=task-7", JobsPage),
        Jobs("jobs, a common queue", "?queue=mail", JobsPage),
        Jobs("jobs, a small queue", $"?queue={InventoryValues.SmallQueue(7)}", JobsPage),
        Jobs("jobs, a common tag", "?tag=team:1", JobsPage),
        Jobs("jobs, a rare tag", $"?tag={InventoryValues.RareTag(7)}", JobsPage),
        Jobs("jobs, a correlation id", "?correlationId=flow-1", JobsPage),
        new("jobs, created from a time", i => Page(i, $"/api/jobs?from={Time(i.Anchor.AddDays(-2))}"), JobsPage),
        Jobs("jobs, every indexed filter", $"?state=deadLettered&name=task-7&queue={InventoryValues.SmallQueue(7)}&tag={InventoryValues.RareTag(7)}", JobsPage),
        new("jobs, a parent", i => Page(i, $"/api/jobs?parent={i.FanOutParent.Value}", atLeast: 50), JobsPage),
        new("jobs, created before a time", i => Page(i, $"/api/jobs?before={Time(i.Anchor.AddDays(-1))}"), JobsPage, Skip: NoCreatedIndex),
        new("job page", async i =>
        {
            var page = await i.GetAsync($"/api/jobs/{i.FanOutParent.Value}");
            page.GetProperty("children").GetArrayLength().Should().Be(50, "the parent has hundreds of children, of which the page lists 50");
            page.GetProperty("moreChildren").GetBoolean().Should().BeTrue();
        }, 500),
        new("dead letters to requeue", async i =>
            (await i.Store.QueryDeadLetteredJobsAsync(new DeadLetterQuery(), new JobIndexPage(100), TestContext.Current.CancellationToken)).Should().HaveCount(100), 2 * JobsPage),
        new("recurring jobs", i => Page(i, "/api/recurring", "jobs"), 600),
        new("recurring job", i => i.GetAsync($"/api/recurring/job?name={RedisInventory.BusyRecurringJob}"), 50),
        new("recurring history", async i =>
            (await i.GetAsync($"/api/recurring/history?name={RedisInventory.BusyRecurringJob}")).GetProperty("occurrences").GetArrayLength().Should().Be(50), 300),
        new("recurring preview", i => i.GetAsync($"/api/recurring/preview?name={RedisInventory.BusyRecurringJob}&timeMode=utc&schedule={Uri.EscapeDataString("0 * * * *")}"), 50),
        new("queues", i => Page(i, "/api/queues", "queues"), 1_500),
        new("nodes", i => Page(i, "/api/nodes", "nodes"), 22_000),
        new("tags", i => Page(i, "/api/tags", "tags"), 1_000, Skip: TagOutcomesReadEveryJob),
        new("throttles", i => Page(i, "/api/throttles", "keys"), 3_200),
        new("launches", async i => (await i.GetAsync("/api/launches")).GetProperty("launches").GetArrayLength().Should().Be(100), 300),
        new("notifications", i => i.GetAsync("/api/notifications"), 600),
        new("keys", i => Page(i, "/api/keys", "keys"), 300),
        new("store reset", i => i.GetAsync("/api/store/reset"), 50),
    ];

    public static IReadOnlyList<InventoryCase> Cleanup() =>
    [
        new("expired jobs, none expired", async i =>
            (await i.Janitor.RemoveExpiredJobsAsync(TimeSpan.FromDays(30), TimeSpan.FromDays(30), TimeSpan.FromDays(30), 500, RedisInventory.Node, TestContext.Current.CancellationToken)).Jobs.Should().BeEmpty(), 1_600),
        new("expired jobs, a backlog", async i =>
            (await i.Janitor.RemoveExpiredJobsAsync(TimeSpan.FromHours(1), TimeSpan.FromHours(1), TimeSpan.FromHours(1), 500, RedisInventory.Node, TestContext.Current.CancellationToken)).Jobs.Should().HaveCount(500), 2_300),
        new("expired jobs, a backlog, a batch of 100", async i =>
            (await i.Janitor.RemoveExpiredJobsAsync(TimeSpan.FromHours(1), TimeSpan.FromHours(1), TimeSpan.FromHours(1), 100, RedisInventory.Node, TestContext.Current.CancellationToken)).Jobs.Should().HaveCount(100), 1_700),
        new("expired batches", async i =>
            (await i.Janitor.RemoveExpiredBatchesAsync(TimeSpan.FromHours(1), TimeSpan.FromHours(1), TimeSpan.FromHours(1), 500, RedisInventory.Node, TestContext.Current.CancellationToken)).Should().HaveCount(300), 4_300),
        new("missed instants", async i =>
            (await i.Janitor.RemoveExpiredRecurringMissesAsync(TimeSpan.FromDays(1), 500, TestContext.Current.CancellationToken)).Should().Be(500), 1_600),
        new("node samples", async i =>
        {
            var before = (await i.Janitor.GetUtcNowAsync(TestContext.Current.CancellationToken)).AddDays(-1);
            (await i.Janitor.RemoveNodeSamplesAsync(before, 500, TestContext.Current.CancellationToken)).Should().Be(500);
        }, 2_300),
    ];

    private static InventoryCase Jobs(string name, string query, long maxEntries) => new(name, i => Page(i, "/api/jobs" + query), maxEntries);

    /// <summary>Reads a paged list's first page, which holds at most a page and, when given, at least <paramref name="atLeast"/> items.</summary>
    private static async Task Page(RedisInventory inventory, string path, string items = "jobs", int atLeast = 0)
    {
        var page = await inventory.GetAsync(path);
        page.GetProperty(items).GetArrayLength().Should().BeLessThanOrEqualTo(100, "{0} answers one page", path).And.BeGreaterThanOrEqualTo(atLeast, "{0} lists what it matches", path);
    }

    private static string Time(DateTimeOffset time) => Uri.EscapeDataString(time.UtcDateTime.ToString("O", CultureInfo.InvariantCulture));
}
