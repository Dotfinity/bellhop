using Bellhop.Scheduling;
using Bellhop.Storage;

namespace Bellhop.Tests.Conformance;

/// <summary>
/// A store that records every occurrence a stop write skips as skipped by a pause, whether the write paused, orphaned or
/// removed the recurring job.
/// </summary>
internal sealed class OneStopReasonStore(IJobStore inner) : ForwardingJobStore(inner)
{
    public override async Task<IReadOnlyList<RecurringOccurrence>> GetOccurrencesAsync(string recurringJobName, CancellationToken ct) =>
    [
        .. (await base.GetOccurrencesAsync(recurringJobName, ct)).Select(
            o => o.SkipReason is RecurringOccurrenceSkipReason.Orphaned or RecurringOccurrenceSkipReason.Removed
                ? o with { SkipReason = RecurringOccurrenceSkipReason.Paused }
                : o),
    ];
}
