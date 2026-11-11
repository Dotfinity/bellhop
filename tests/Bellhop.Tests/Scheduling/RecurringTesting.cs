using Bellhop.Scheduling;
using Bellhop.Storage;

namespace Bellhop.Tests.Scheduling;

internal static class RecurringTesting
{
    /// <summary>NodeLostAfter by default, and a minute more: a node stopped this long ago no longer counts as running.</summary>
    public static readonly TimeSpan NodeLost = TimeSpan.FromMinutes(6);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>The stored recurring job with the name; null when there is none.</summary>
    public static async Task<RecurringJobRecord?> RecurringAsync(this IJobStore store, string name) =>
        (await store.GetRecurringJobsAsync(Ct)).SingleOrDefault(j => j.Name == name);

    /// <summary>Reads the stored recurring jobs synchronously, for conditions that poll the in-memory store.</summary>
    public static RecurringJobRecord? Recurring(this IJobStore store, string name) =>
        store.GetRecurringJobsAsync(CancellationToken.None).GetAwaiter().GetResult().SingleOrDefault(j => j.Name == name);

    /// <summary>Stores a job directly, as another writer would; the add must land.</summary>
    public static async Task<RecurringJobRecord> AddDirectlyAsync(this IJobStore store, RecurringJobRecord job)
    {
        (await store.AddRecurringJobAsync(job, Ct)).Should().BeTrue($"the test adds {job.Name} to a store without it");
        return (await store.RecurringAsync(job.Name))!;
    }

    /// <summary>
    /// Writes the stored job as <paramref name="edit"/> makes it, or removes it when that gives null, as an operator or
    /// another writer would; the write must land.
    /// </summary>
    public static async Task<RecurringJobRecord?> EditDirectlyAsync(this IJobStore store, string name, Func<RecurringJobRecord, RecurringJobRecord?> edit)
    {
        var read = await store.RecurringAsync(name) ?? throw new InvalidOperationException($"The store has no recurring job {name}.");
        (await store.ReplaceRecurringJobAsync(read, edit(read), Ct)).Should().BeTrue($"nothing else writes {name} meanwhile");
        return await store.RecurringAsync(name);
    }

    /// <summary>
    /// Moves the store's clock on a minute at a time, with a whole heartbeat pass, and so a reconciliation pass, of every
    /// node after each minute, so the nodes stay live while a node stopped before stops counting.
    /// </summary>
    public static async Task PassAsync(ManualClock storeClock, TimeSpan duration, params JobNode[] nodes)
    {
        for (var passed = TimeSpan.Zero; passed < duration; passed += TimeSpan.FromMinutes(1))
        {
            storeClock.Now += TimeSpan.FromMinutes(1);
            await JobNode.RunHeartbeatsAsync(nodes);
        }
    }
}
