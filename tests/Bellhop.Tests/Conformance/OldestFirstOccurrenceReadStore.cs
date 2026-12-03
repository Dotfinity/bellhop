using Bellhop.Scheduling;
using Bellhop.Storage;

namespace Bellhop.Tests.Conformance;

/// <summary>
/// A store whose read of a recurring job's latest occurrences orders them by id the wrong way: the oldest first, as a
/// query that sorts ascending before it limits gives them.
/// </summary>
internal sealed class OldestFirstOccurrenceReadStore(IJobStore inner) : ForwardingJobStore(inner)
{
    public override async Task<IReadOnlyList<RecurringOccurrenceRun>> GetLatestOccurrencesAsync(string recurringJobName, int maxCount, CancellationToken ct)
    {
        var newestFirst = await base.GetLatestOccurrencesAsync(recurringJobName, int.MaxValue, ct);
        return [.. newestFirst.Reverse().Take(maxCount)];
    }
}
