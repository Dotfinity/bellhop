using Bellhop.Jobs;
using Bellhop.Storage;

namespace Bellhop.Tests.Conformance;

/// <summary>
/// A store whose promotion reports the next due time of every namespace on its storage, not only its own, as a seek that
/// leaves out the namespace does. It moves only its own namespace's jobs, as a correct store does.
/// </summary>
/// <remarks>
/// A decorator sees only the namespace it wraps, so this one reaches the others through the in-memory store's views of
/// them, for the namespaces <see cref="Storage.Conformance.Jobs.NamespaceConformance"/> runs its checks with. Over any other
/// store it changes nothing.
/// </remarks>
internal sealed class OtherNamespacesNextDueStore(IJobStore inner) : ForwardingJobStore(inner)
{
    private static readonly string[] _suiteNamespaces = ["orders", "billing", StoreNamespace.Default];

    public override async Task<JobPromotion> PromoteDueJobsAsync(int maxCount, TimeSpan lookAhead, string node, CancellationToken ct)
    {
        var promotion = await base.PromoteDueJobsAsync(maxCount, lookAhead, node, ct);
        if (Inner is not InMemoryJobStore memory)
        {
            return promotion;
        }

        var now = await memory.GetUtcNowAsync(ct);
        var until = lookAhead >= DateTimeOffset.MaxValue - now ? DateTimeOffset.MaxValue : now + lookAhead;
        var nextDue = _suiteNamespaces
            .Select(memory.ForNamespace)
            .Where(other => !ReferenceEquals(other, memory))
            .SelectMany(other => other.ListJobs())
            .Select(job => job.State switch
            {
                JobState.Scheduled => job.ScheduledAt,
                JobState.Failed => job.RetryAt,
                _ => null,
            })
            .Where(due => due > now && due <= until)
            .Select(due => due - now)
            .Append(promotion.NextDueIn)
            .Min();
        return new JobPromotion(promotion.Promoted, nextDue);
    }
}
