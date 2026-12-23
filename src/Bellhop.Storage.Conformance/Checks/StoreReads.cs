using Bellhop.Jobs;
using Bellhop.Nodes;
using Bellhop.Notifications;
using Bellhop.Scheduling;
using Bellhop.Storage;

namespace Bellhop.Storage.Conformance.Checks;

/// <summary>The contract's calls as most tests make them: a create of its own transaction, and reads of everything a store holds of one kind.</summary>
internal static class StoreReads
{
    /// <summary>Creates the job in a write of its own.</summary>
    public static Task<JobCreation> CreateJobAsync(this IJobStore store, NewJob job, string node, CancellationToken ct) =>
        store.CreateJobAsync(job, null, node, ct);

    /// <summary>What a create answers; null when it is refused because a job under the Error policy found its key held.</summary>
    public static async Task<T?> NullIfRefusedAsync<T>(this IJobStore store, Func<IJobStore, Task<T>> create)
        where T : class?
    {
        try
        {
            return await create(store);
        }
        catch (DuplicateJobException)
        {
            return null;
        }
    }

    /// <summary>Each queue that has an enqueued job, with how many it has.</summary>
    public static async Task<IReadOnlyDictionary<string, long>> GetQueueDepthsAsync(this IJobStore store, CancellationToken ct) =>
        (await store.GetQueuesAsync(null, 1000, ct)).Where(q => q.Depth > 0).ToDictionary(q => q.Name, q => q.Depth, StringComparer.Ordinal);

    /// <summary>Every occurrence of the recurring job named, oldest first.</summary>
    public static async Task<IReadOnlyList<RecurringOccurrence>> AllOccurrencesAsync(this IJobStore store, string recurringJobName, CancellationToken ct) =>
        [.. (await store.GetOccurrencesAsync(recurringJobName, int.MaxValue, ct)).Select(run => run.Occurrence).Reverse()];

    /// <summary>Every recurring job of the store's namespace, by name.</summary>
    public static Task<IReadOnlyList<RecurringJobRecord>> GetRecurringJobsAsync(this IJobStore store, CancellationToken ct) =>
        store.GetRecurringJobsAsync(null, null, ct);

    /// <summary>Every notification delivery, oldest first.</summary>
    public static async Task<IReadOnlyList<NotificationDelivery>> AllDeliveriesAsync(this IJobStore store, CancellationToken ct) =>
        [.. (await store.GetLatestNotificationDeliveriesAsync(null, int.MaxValue, ct)).Reverse()];

    /// <summary>Every API key created on the dashboards given, by default the checks' own, ordered by name.</summary>
    public static async Task<IReadOnlyList<ApiKeyInfo>> AllApiKeysAsync(this IJobStore store, CancellationToken ct, params string[] dashboards)
    {
        var keys = new List<ApiKeyInfo>();
        foreach (var dashboard in dashboards.Length == 0 ? [ApiKeyStoreChecks.Dashboard] : dashboards)
        {
            keys.AddRange(await store.GetApiKeyPageAsync(dashboard, null, 1000, ct));
        }

        return [.. keys.OrderBy(key => key.Name, StringComparer.Ordinal)];
    }

    /// <summary>The samples taken since the time given of every node that took one, at most 1000 nodes.</summary>
    public static async Task<IReadOnlyList<NodeSample>> AllNodeSamplesAsync(this IJobStore store, DateTimeOffset since, CancellationToken ct)
    {
        // No heartbeat is that late, so only the samples make a node seen.
        var nodes = await store.GetSeenNodePageAsync(DateTimeOffset.MaxValue, since, null, 1000, ct);
        return await store.GetNodeSamplesAsync(since, [.. nodes.Select(node => node.Node)], ct);
    }
}
