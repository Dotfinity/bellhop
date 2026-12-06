using System.Globalization;
using System.Text.Json;
using Bellhop.Jobs;
using Bellhop.Storage;

namespace Bellhop.Redis.Tests.TestSupport;

/// <summary>
/// Every read behind the dashboard's pages and JSON API and every retention cleanup, as cases of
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
    private const long _jobsPage = 400;

    // The jobs list's page when the request names no limit, which every filter the seed fills at half the jobs fills.
    private const int _defaultJobs = 50;

    private static readonly string[] _states = [.. Enum.GetValues<JobState>().Select(s => JsonNamingPolicy.CamelCase.ConvertName(s.ToString()))];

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
        Jobs("jobs, no filter", "", _defaultJobs, _jobsPage),
        Jobs("jobs, a limit of 100", "?limit=100", 100, 2 * _jobsPage),
        new("jobs, the page after a job", i => Page(i, $"/api/jobs?after={i.Middle.Value}", _defaultJobs), _jobsPage),
        .. _states.Select(s => Jobs($"jobs, state {s}", $"?state={s}", _defaultJobs, _jobsPage)),
        Jobs("jobs, a common name", "?name=send-email", _defaultJobs, _jobsPage),
        Jobs("jobs, a rare name", "?name=task-7", _defaultJobs, _jobsPage),
        Jobs("jobs, a common queue", "?queue=mail", _defaultJobs, _jobsPage),
        Jobs("jobs, a small queue", $"?queue={InventoryValues.SmallQueue(7)}", 20, _jobsPage),
        Jobs("jobs, a common tag", "?tag=team:1", _defaultJobs, _jobsPage),
        Jobs("jobs, a rare tag", $"?tag={InventoryValues.RareTag(7)}", 20, _jobsPage),
        Jobs("jobs, a correlation id", "?correlationId=flow-1", _defaultJobs, _jobsPage),
        new("jobs, created from a time", i => Page(i, $"/api/jobs?from={Time(i.Anchor.AddDays(-2))}", _defaultJobs), _jobsPage),
        Jobs("jobs, every indexed filter", $"?state=deadLettered&name=task-7&queue={InventoryValues.SmallQueue(7)}&tag={InventoryValues.RareTag(7)}", 20, _jobsPage),
        new("jobs, a parent", i => Page(i, $"/api/jobs?parent={i.FanOutParent.Value}", _defaultJobs), _jobsPage),
        new("jobs, created before a time", i => Page(i, $"/api/jobs?before={Time(i.Anchor.AddDays(-1))}", _defaultJobs), _jobsPage, Skip: NoCreatedIndex),
        new("job page", async i =>
        {
            var page = await i.GetAsync($"/api/jobs/{i.FanOutParent.Value}");
            page.GetProperty("children").GetArrayLength().Should().Be(50, "the parent has hundreds of children, of which the page lists 50");
            page.GetProperty("moreChildren").GetBoolean().Should().BeTrue();
        }, 500),
        new("dead letters to requeue", async i =>
            (await i.Store.QueryDeadLetteredJobsAsync(new DeadLetterQuery(), new JobIndexPage(100), TestContext.Current.CancellationToken)).Should().HaveCount(100), 2 * _jobsPage),
        new("recurring jobs", i => Page(i, "/api/recurring", 100, "jobs"), 600),
        new("recurring job", async i =>
            (await i.GetAsync($"/api/recurring/job?name={RedisInventory.BusyRecurringJob}")).GetProperty("name").GetString().Should().Be(RedisInventory.BusyRecurringJob), 50),
        new("recurring history", async i =>
            (await i.GetAsync($"/api/recurring/history?name={RedisInventory.BusyRecurringJob}")).GetProperty("occurrences").GetArrayLength().Should().Be(50), 300),
        new("recurring preview", async i =>
            (await i.GetAsync($"/api/recurring/preview?name={RedisInventory.BusyRecurringJob}&timeMode=utc&schedule={Uri.EscapeDataString("0 * * * *")}"))
                .GetProperty("occurrences").GetArrayLength().Should().BePositive(), 50),
        new("queues", i => Page(i, "/api/queues", 100, "queues"), 1_500),
        new("nodes", i => Page(i, "/api/nodes", 25, "nodes"), 22_000),
        new("tags", i => Page(i, "/api/tags", 100, "tags"), 1_000, Skip: TagOutcomesReadEveryJob),
        new("throttles", i => Page(i, "/api/throttles", 100, "keys"), 3_200),
        new("launches", async i => (await i.GetAsync("/api/launches")).GetProperty("launches").GetArrayLength().Should().Be(100), 300),
        new("notifications", async i =>
        {
            var notifications = await i.GetAsync("/api/notifications");
            notifications.GetProperty("lease").ValueKind.Should().Be(JsonValueKind.Object, "the seed holds the lease");
            notifications.GetProperty("deliveries").GetArrayLength().Should().Be(50, "the latest deliveries fill a page");
            notifications.GetProperty("failed").GetArrayLength().Should().Be(50, "the latest failed deliveries fill a page");
        }, 600),
        new("keys", i => Page(i, "/api/keys", 100, "keys"), 300),
        new("store reset", async i =>
            (await i.GetAsync("/api/store/reset")).GetProperty("reset").GetProperty("resetAt").ValueKind.Should().Be(JsonValueKind.String, "the seed records a reset"), 50),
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

    private static InventoryCase Jobs(string name, string query, int atLeast, long maxEntries) =>
        new(name, i => Page(i, "/api/jobs" + query, atLeast), maxEntries);

    /// <summary>
    /// Reads a paged list's first page, which holds at most a page and at least <paramref name="atLeast"/> items, what the
    /// seed holds for it at half the jobs: a read that finds nothing sends little, so without it a filter that matched
    /// nothing would pass.
    /// </summary>
    private static async Task Page(RedisInventory inventory, string path, int atLeast, string items = "jobs")
    {
        var page = await inventory.GetAsync(path);
        page.GetProperty(items).GetArrayLength().Should().BeLessThanOrEqualTo(100, "{0} answers one page", path).And.BeGreaterThanOrEqualTo(atLeast, "{0} lists what it matches", path);
    }

    private static string Time(DateTimeOffset time) => Uri.EscapeDataString(time.UtcDateTime.ToString("O", CultureInfo.InvariantCulture));
}
