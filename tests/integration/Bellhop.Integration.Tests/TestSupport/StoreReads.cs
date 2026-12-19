using Bellhop.Jobs;
using Bellhop.Storage;

namespace Bellhop.Tests.TestSupport;

/// <summary>Synchronous reads of a store's jobs.</summary>
internal static class StoreReads
{
    /// <summary>Reads a job from the in-memory store behind the node, synchronously, for conditions that poll it.</summary>
    public static JobInfo Job(this IJobStore store, JobId id) =>
        store.GetJobAsync(id, CancellationToken.None).GetAwaiter().GetResult()
            ?? throw new InvalidOperationException($"The store has no job {id}.");

    public static IReadOnlyList<JobTransition> History(this IJobStore store, JobId id) =>
        store.GetJobHistoryAsync(id, CancellationToken.None).GetAwaiter().GetResult()
            ?? throw new InvalidOperationException($"The store has no job {id}.");

    /// <summary>The jobs the store shows as processing under the node's lease.</summary>
    public static int ClaimsHeldBy(this IJobStore store, string node, IEnumerable<JobId> ids) =>
        Snapshot(store, ids).Count(job => job is { State: JobState.Processing } && job.LeaseOwner == node);

    /// <summary>The jobs the store shows as processing under the node's lease, with that lease not yet ended at <paramref name="now"/>.</summary>
    public static int UnexpiredClaimsHeldBy(this IJobStore store, string node, IEnumerable<JobId> ids, DateTimeOffset now) =>
        Snapshot(store, ids).Count(job => job is { State: JobState.Processing, LeaseExpiresAt: { } end } && job.LeaseOwner == node && end > now);

    // Read one by one, a job that finishes part way through and the job then claimed in its slot are both counted, so
    // the in-memory store's jobs are read in one locked pass.
    private static IEnumerable<JobInfo> Snapshot(IJobStore store, IEnumerable<JobId> ids)
    {
        var wanted = ids.ToHashSet();
        return (store is ObservedStore observed ? observed.Inner : store) is InMemoryJobStore memory
            ? memory.ListJobs().Where(job => wanted.Contains(job.Id))
            : wanted.Select(store.Job);
    }

    /// <summary>The failed attempts the job's history keeps, oldest first.</summary>
    public static IReadOnlyList<JobTransition> Failures(this IJobStore store, JobId id) =>
        [.. store.History(id).Where(t => t.Failure is not null)];
}
