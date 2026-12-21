using Bellhop.Storage;

namespace Bellhop.Tests.Conformance;

/// <summary>
/// A store that lets one more occurrence wait than the recurring job's maximum, as a check of the waiting count that
/// compares with "at most" instead of "fewer than" does.
/// </summary>
internal sealed class OverfullQueueStore(IJobStore inner) : ForwardingJobStore(inner)
{
    public override Task<OccurrenceDecision> CreateOccurrenceAsync(NewOccurrence occurrence, string node, CancellationToken ct) =>
        base.CreateOccurrenceAsync(
            occurrence is null
                ? null!
                : new NewOccurrence(occurrence.RecurringJobName, occurrence.Job, occurrence.OverlapPolicy, occurrence.MaxQueuedOccurrences + 1, occurrence.ScheduledFor),
            node,
            ct);
}
