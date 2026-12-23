using Bellhop.Scheduling;
using Bellhop.Storage;

namespace Bellhop.Tests.Conformance;

/// <summary>
/// A store that records every occurrence a stop write skips as skipped by a pause, whether the write paused, orphaned or
/// removed the recurring job.
/// </summary>
internal sealed class OneStopReasonStore(IJobStore inner) : ForwardingJobStore(inner)
{
    public override async Task<IReadOnlyList<RecurringOccurrenceRun>> GetOccurrencesAsync(string recurringJobName, int maxCount, CancellationToken ct) =>
    [
        .. (await base.GetOccurrencesAsync(recurringJobName, maxCount, ct)).Select(
            run => run.Occurrence.SkipReason is RecurringOccurrenceSkipReason.Orphaned or RecurringOccurrenceSkipReason.Removed
                ? run with { Occurrence = run.Occurrence with { SkipReason = RecurringOccurrenceSkipReason.Paused } }
                : run),
    ];
}
