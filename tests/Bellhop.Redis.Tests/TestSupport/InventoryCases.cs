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
    /// <summary>Why a page of the jobs list by parent alone, and the job page, are not run on Redis.</summary>
    public const string NoParentIndex =
        "Blocked by a defect of the Redis store: no index lists a job's children, so a page of jobs by parent with no indexed filter " +
        "(state, name, queue, tag, correlation id) walks the index of every job of the namespace from the newest, reading each job's " +
        "hash, until the page fills or the index ends (RedisJobStore.QueryJobsAsync), and with an indexed filter walks that filter's " +
        "index so: every dead-lettered job for a parent's dead-lettered children. The job page reads its children so " +
        "(DashboardJobs: JobQuery(parentId)), so each view of a job with fewer than 51 children reads every job.";

    /// <summary>Why a page of the jobs list created before a time is not run on Redis.</summary>
    public const string NoCreatedIndex =
        "Blocked by a defect of the Redis store: no index orders jobs by creation time, so a page of jobs created before a time, " +
        "or within a range below a cursor, walks every newer job's hash of the index it reads, every job's with no indexed filter, " +
        "from the newest (RedisJobStore.QueryJobsAsync, QueryDeadLetteredJobsAsync).";

    /// <summary>Why the tags page is not run on Redis.</summary>
    public const string TagOutcomesReadEveryJob =
        "Blocked by a defect of the Redis store: the tags page counts each listed tag's Succeeded and DeadLettered jobs by reading the " +
        "state of every job the tag's set lists, in ZRANGEBYSCORE ... LIMIT 100 steps with an HGET a job (RedisJobStore.GetTagSummariesAsync, " +
        "CountOutcomesAsync), so a page of tags reads every job of its tags: 37,442 commands with 50,000 jobs stored, 73,943 with 100,000.";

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
        new("jobs, a parent", i => Page(i, $"/api/jobs?parent={i.FanOutParent.Value}"), JobsPage, Skip: NoParentIndex),
        new("jobs, created before a time", i => Page(i, $"/api/jobs?before={Time(i.Anchor.AddDays(-1))}"), JobsPage, Skip: NoCreatedIndex),
        new("job page", i => i.GetAsync($"/api/jobs/{i.FanOutParent.Value}"), 500, Skip: NoParentIndex),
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

    /// <summary>Reads a paged list's first page, which holds at most a page.</summary>
    private static async Task Page(RedisInventory inventory, string path, string items = "jobs")
    {
        var page = await inventory.GetAsync(path);
        page.GetProperty(items).GetArrayLength().Should().BeLessThanOrEqualTo(100, "{0} answers one page", path);
    }

    private static string Time(DateTimeOffset time) => Uri.EscapeDataString(time.UtcDateTime.ToString("O", CultureInfo.InvariantCulture));
}
