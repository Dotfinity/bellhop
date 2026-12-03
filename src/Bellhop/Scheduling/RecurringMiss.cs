using System.Globalization;
using Bellhop.Storage;

namespace Bellhop.Scheduling;

/// <summary>
/// A record of a recurring job's missed due instants and how they were handled, which the store writes in the same
/// write that moved the job's next run past them, or paused, orphaned or removed it while they were overdue. One write
/// that misses instants records one miss, however many instants it covers. <see cref="IJobStore.GetRecurringMissesAsync"/>
/// reads them.
/// </summary>
/// <remarks>
/// The record is a snapshot of that write: an occurrence it lists as waiting may start or be skipped later, which its
/// own state shows, not this record. It belongs to the name, as occurrences do, and is kept after the job is removed
/// until retention cleanup removes it, once <see cref="BellhopOptions.RetentionDeadLettered"/> has passed since it was
/// recorded.
/// </remarks>
public sealed record RecurringMiss
{
    /// <summary>
    /// Gets the id the store gave the record. Ids increase in the order records are written, across every recurring job,
    /// and are never reused.
    /// </summary>
    public required long Id { get; init; }

    /// <summary>Gets the name of the recurring job whose instants were missed.</summary>
    public required string RecurringJobName { get; init; }

    /// <summary>Gets the first missed instant, by the store's clock.</summary>
    public required DateTimeOffset FirstMissed { get; init; }

    /// <summary>Gets the last missed instant, by the store's clock; <see cref="FirstMissed"/> when one was missed.</summary>
    public required DateTimeOffset LastMissed { get; init; }

    /// <summary>Gets how many due instants were missed, at least 1.</summary>
    public required long MissedCount { get; init; }

    /// <summary>
    /// Gets the occurrences the misfire policy created for the missed instants, oldest first, each as the write decided
    /// it: started, waiting or skipped by the overlap policy. A <see cref="MisfirePolicy.RunOnce"/> occurrence is for the
    /// oldest on-time instant, or the most recent due instant when none was on time, and covers every missed one; a
    /// <see cref="MisfirePolicy.RunAll"/> occurrence covers its own instant. Empty when every missed instant was dropped.
    /// </summary>
    public required IReadOnlyList<RecurringOccurrence> Occurrences { get; init; }

    /// <summary>Gets how many of the missed instants, the oldest ones, got no occurrence; 0 when none was dropped.</summary>
    public required long DroppedCount { get; init; }

    /// <summary>Gets what dropped them; null when <see cref="DroppedCount"/> is 0.</summary>
    public RecurringMissDropReason? DroppedBy { get; init; }

    /// <summary>Gets when the record was written, by the store's clock.</summary>
    public required DateTimeOffset RecordedAt { get; init; }

    /// <inheritdoc/>
    public override string ToString() =>
        string.Create(
            CultureInfo.InvariantCulture,
            $"Miss {Id} of {RecurringJobName}: {MissedCount} from {FirstMissed:O} to {LastMissed:O}, {Occurrences.Count} occurrences, {DroppedCount} dropped{(DroppedBy is null ? string.Empty : $" by {DroppedBy}")}");
}
