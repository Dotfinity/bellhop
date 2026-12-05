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
        ids.Count(id => store.Job(id) is { State: JobState.Processing } job && job.LeaseOwner == node);

    /// <summary>The jobs the store shows as processing under the node's lease, with that lease not yet ended at <paramref name="now"/>.</summary>
    public static int UnexpiredClaimsHeldBy(this IJobStore store, string node, IEnumerable<JobId> ids, DateTimeOffset now) =>
        ids.Count(id => store.Job(id) is { State: JobState.Processing, LeaseExpiresAt: { } end } job && job.LeaseOwner == node && end > now);

    /// <summary>The failed attempts the job's history keeps, oldest first.</summary>
    public static IReadOnlyList<JobTransition> Failures(this IJobStore store, JobId id) =>
        [.. store.History(id).Where(t => t.Failure is not null)];
}
