using Bellhop.Jobs;
using Bellhop.Scheduling;
using Bellhop.Storage;

namespace Bellhop.Tests.Conformance;

/// <summary>
/// A store whose read of a recurring job's latest occurrences gives each job's first attempt instead of its latest: the
/// start and end of the earliest run in the job's history, as a query that takes the first processing transition gives
/// them. A job that ran once reads as it should, so only a retried job shows it.
/// </summary>
internal sealed class FirstAttemptOccurrenceReadStore(IJobStore inner) : ForwardingJobStore(inner)
{
    public override async Task<IReadOnlyList<RecurringOccurrenceRun>> GetLatestOccurrencesAsync(string recurringJobName, int maxCount, CancellationToken ct)
    {
        var runs = await base.GetLatestOccurrencesAsync(recurringJobName, maxCount, ct);
        var read = new List<RecurringOccurrenceRun>(runs.Count);
        foreach (var run in runs)
        {
            if (run.AttemptStartedAt is null || await Inner.GetJobHistoryAsync(run.Occurrence.JobId!, ct) is not { } history)
            {
                read.Add(run);
                continue;
            }

            var start = history.Select((transition, index) => (transition, index)).First(t => t.transition.To == JobState.Processing);
            var end = history.Skip(start.index + 1).FirstOrDefault(t => t.From == JobState.Processing);
            read.Add(run with { AttemptStartedAt = start.transition.At, AttemptEndedAt = end?.At });
        }

        return read;
    }
}
