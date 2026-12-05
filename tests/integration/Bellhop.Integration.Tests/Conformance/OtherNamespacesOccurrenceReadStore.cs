using Bellhop.Scheduling;
using Bellhop.Storage;

namespace Bellhop.Tests.Conformance;

/// <summary>
/// A store whose read of a recurring job's latest occurrences gives the name's occurrences in every namespace on its
/// storage, not only its own, newest first by id, as a query that leaves out the namespace does.
/// </summary>
/// <remarks>
/// A decorator sees only the namespace it wraps, so this one reaches the others through the in-memory store's views of
/// them, for the namespaces <see cref="Storage.Conformance.Jobs.NamespaceConformance"/> runs its checks with. Over any other
/// store it changes nothing.
/// </remarks>
internal sealed class OtherNamespacesOccurrenceReadStore(IJobStore inner) : ForwardingJobStore(inner)
{
    private static readonly string[] _suiteNamespaces = ["orders", "billing", StoreNamespace.Default];

    public override async Task<IReadOnlyList<RecurringOccurrenceRun>> GetLatestOccurrencesAsync(string recurringJobName, int maxCount, CancellationToken ct)
    {
        var own = await base.GetLatestOccurrencesAsync(recurringJobName, maxCount, ct);
        if (Inner is not InMemoryJobStore memory)
        {
            return own;
        }

        var all = new List<RecurringOccurrenceRun>(own);
        foreach (var other in _suiteNamespaces.Select(memory.ForNamespace).Where(other => !ReferenceEquals(other, memory)))
        {
            all.AddRange(await other.GetLatestOccurrencesAsync(recurringJobName, maxCount, ct));
        }

        return [.. all.OrderByDescending(run => run.Occurrence.Id).Take(maxCount)];
    }
}
