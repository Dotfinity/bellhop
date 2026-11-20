using System.Globalization;
using Bellhop.Jobs;
using Bellhop.Storage;

namespace Bellhop.Scheduling;

/// <summary>
/// One occurrence of a recurring job, as the store keeps it: the instant it was created for and what its overlap
/// policy decided. <see cref="IJobStore.CreateOccurrenceAsync"/> creates it and
/// <see cref="IJobStore.StartWaitingOccurrencesAsync"/> starts it when it waited.
/// </summary>
public sealed record RecurringOccurrence
{
    /// <summary>
    /// Gets the id the store gave the occurrence. Ids increase in the order occurrences are created, across every
    /// recurring job, and are never reused, so of two occurrences the one with the smaller id is the earlier.
    /// </summary>
    public required long Id { get; init; }

    /// <summary>
    /// Gets the name of the recurring job the occurrence belongs to. Occurrences belong to the name, so those of a
    /// removed job still count for one created again with its name.
    /// </summary>
    public required string RecurringJobName { get; init; }

    /// <summary>Gets what was done about the occurrence.</summary>
    public required RecurringOccurrenceState State { get; init; }

    /// <summary>Gets the instant the occurrence is for, by the store's clock; for a trigger now, when it was created.</summary>
    public required DateTimeOffset ScheduledFor { get; init; }

    /// <summary>Gets the id of the job the occurrence enqueued; null unless it is <see cref="RecurringOccurrenceState.Started"/>.</summary>
    public JobId? JobId { get; init; }

    /// <summary>Gets why the occurrence was skipped; null unless it is <see cref="RecurringOccurrenceState.Skipped"/>.</summary>
    public RecurringOccurrenceSkipReason? SkipReason { get; init; }

    /// <inheritdoc/>
    public override string ToString() =>
        string.Create(
            CultureInfo.InvariantCulture,
            $"Occurrence {Id} of {RecurringJobName} for {ScheduledFor:O}: {State}{(JobId is null ? string.Empty : $" as job {JobId}")}{(SkipReason is null ? string.Empty : $" ({SkipReason})")}");
}
