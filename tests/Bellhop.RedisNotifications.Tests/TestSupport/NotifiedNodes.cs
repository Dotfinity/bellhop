using Bellhop.Jobs;
using Bellhop.Storage;

namespace Bellhop.RedisNotifications.Tests.TestSupport;

/// <summary>Nodes with UseRedisNotifications on a SQL store, as the integration tests start them.</summary>
internal static class NotifiedNodes
{
    /// <summary>A poll interval no test waits for: a node claims before it only when woken.</summary>
    public static IDictionary<string, string?> DayLongPoll => new Dictionary<string, string?> { ["Bellhop:PollInterval"] = "1.00:00:00" };

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>A key prefix of one test's own, so no other test's signals reach its nodes.</summary>
    public static string Prefix() => $"bt-{Guid.NewGuid():N}:";

    /// <summary>The connection string of <paramref name="redis"/> with a client name, by which the recording tells the node's lines.</summary>
    public static string Connection(RedisServer redis, string clientName) => $"{redis.ConnectionString},name={clientName}";

    /// <summary>
    /// A worker whose store's own notifications are muted (PostgreSQL's NOTIFY), so only a Redis wake-up or its poll ends
    /// its waits for work.
    /// </summary>
    public static Task<JobNode> StartWorkerAsync(IJobStore store, string redis, string prefix, IDictionary<string, string?>? configuration = null) =>
        JobNode.StartAsync(
            new ObservedStore(store) { WaitForWork = ct => Task.Delay(Timeout.Infinite, ct) },
            worker: true,
            configure: b => b.UseRedisNotifications(redis, o => o.KeyPrefix = prefix),
            configuration: configuration);

    /// <summary>A node that only enqueues.</summary>
    public static Task<JobNode> StartClientAsync(IJobStore store, string redis, string prefix) =>
        JobNode.StartAsync(store, configure: b => b.UseRedisNotifications(redis, o => o.KeyPrefix = prefix));

    /// <summary>
    /// Waits until the worker has made more than <paramref name="waitsBefore"/> waits for work. Its poll's timer starts
    /// before each wait, and the first wait ends once it has subscribed, so after two the worker is idle and listening.
    /// </summary>
    public static Task UntilWaitingAsync(JobNode worker, int waitsBefore = 1) =>
        Eventually.Async(() => worker.Store.WorkWaits > waitsBefore, "the worker waits for work", timeout: TimeSpan.FromSeconds(30));

    /// <summary>Waits until the job succeeded in the store, in real time; the nodes' clocks are not moved.</summary>
    public static async Task<JobInfo> UntilSucceededAsync(IJobStore store, JobId id)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        while (true)
        {
            var job = await store.GetJobAsync(id, Ct);
            if (job?.State == JobState.Succeeded)
            {
                return job;
            }

            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException($"Job {id} did not succeed; it is {job?.State.ToString() ?? "gone"}.");
            }

            await Task.Delay(10, Ct);
        }
    }

    /// <summary>The node that claimed the job's last attempt, as its history records it.</summary>
    public static async Task<string> ClaimedByAsync(IJobStore store, JobId id) =>
        (await store.GetJobHistoryAsync(id, Ct))!.Last(t => t.To == JobState.Processing).Node;

    /// <summary>Enqueues a job through the node's client.</summary>
    public static async Task<JobId> EnqueueAsync(JobNode node, int n = 1) =>
        (await node.Client.EnqueueAsync(new PlainJob($"user{n}@example.com", n), ct: Ct)).JobId;
}
