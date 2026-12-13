using Bellhop.Jobs;
using Bellhop.Scheduling;

namespace Bellhop.Storage;

/// <summary>
/// An occurrence that a new one of its name may find in the way or supersede, as a SQL store reads it: with its job's
/// state only while that job is unfinished.
/// </summary>
internal sealed record OpenOccurrence(long Id, RecurringOccurrenceState State, long? JobId, JobState? JobState)
{
    /// <summary>Waiting, or started with an unfinished job: an Unroutable one holds nothing back.</summary>
    public bool IsInTheWay => State == RecurringOccurrenceState.Waiting || (JobState is { } state && state != Jobs.JobState.Unroutable);
}
