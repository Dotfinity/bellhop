using Bellhop.Jobs;
using Bellhop.Scheduling;

namespace Bellhop.Storage;

/// <summary>
/// The rules every store applies to recurring job writes, and the occurrence records the SQL stores build, kept in one
/// place so they cannot drift.
/// </summary>
internal static class RecurringRules
{
    /// <summary>
    /// Why a write from the stored <paramref name="read"/> to <paramref name="replacement"/> skips the name's waiting
    /// occurrences; null when it does not. An add skips those a trigger that landed after the name's removal left.
    /// </summary>
    public static RecurringOccurrenceSkipReason? StopReason(RecurringJobRecord? read, RecurringJobRecord? replacement) =>
        replacement switch
        {
            _ when read is null || replacement is null => RecurringOccurrenceSkipReason.Removed,
            { State: RecurringJobState.Orphaned } when read.State != RecurringJobState.Orphaned => RecurringOccurrenceSkipReason.Orphaned,
            { State: RecurringJobState.Paused } when read.State == RecurringJobState.Active => RecurringOccurrenceSkipReason.Paused,
            _ => null,
        };

    /// <summary>The failure of an add whose name another namespace holds, which it does not name.</summary>
    public static InvalidOperationException NameHeldElsewhere(string name) => new(
        $"The recurring job \"{name}\" cannot be added: recurring job names are unique across the store, and " +
        "another application's namespace holds this one. Give the recurring job another name.");

    /// <summary>The occurrence a SQL store returns from a decision, a start or a skip.</summary>
    public static RecurringOccurrence Occurrence(
        long id, string name, RecurringOccurrenceState state, DateTimeOffset scheduledFor, JobId? jobId, RecurringOccurrenceSkipReason? skipReason) => new()
    {
        Id = id,
        RecurringJobName = name,
        State = state,
        ScheduledFor = scheduledFor,
        JobId = jobId,
        SkipReason = skipReason,
    };
}
