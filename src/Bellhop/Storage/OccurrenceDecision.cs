using Bellhop.Jobs;
using Bellhop.Scheduling;

namespace Bellhop.Storage;

/// <summary>
/// What one write of <see cref="IJobStore.CreateOccurrenceAsync"/> or <see cref="IJobStore.StartWaitingOccurrencesAsync"/>
/// did: the occurrence as it left it, the job it enqueued, and the earlier occurrences' jobs it cancelled.
/// </summary>
public sealed class OccurrenceDecision
{
    /// <summary>Creates the answer.</summary>
    /// <param name="occurrence">The occurrence as the write left it.</param>
    /// <param name="job">The job the write enqueued for the occurrence, as stored; null unless it started.</param>
    /// <param name="cancellations">
    /// The earlier occurrences' jobs the write cancelled, or whose cancellation it requested, each as the write left it;
    /// empty when there are none.
    /// </param>
    /// <exception cref="ArgumentNullException"><paramref name="occurrence"/> or <paramref name="cancellations"/> is null.</exception>
    public OccurrenceDecision(RecurringOccurrence occurrence, JobInfo? job, IReadOnlyList<JobCancellation> cancellations)
    {
        ArgumentNullException.ThrowIfNull(occurrence);
        ArgumentNullException.ThrowIfNull(cancellations);
        Occurrence = occurrence;
        Job = job;
        Cancellations = cancellations;
    }

    /// <summary>Gets the occurrence as the write left it.</summary>
    public RecurringOccurrence Occurrence { get; }

    /// <summary>Gets the job the write enqueued for the occurrence, as stored; null unless it started.</summary>
    public JobInfo? Job { get; }

    /// <summary>
    /// Gets the earlier occurrences' jobs the write cancelled, or whose cancellation it requested: Unroutable ones it
    /// superseded, and under <see cref="OverlapPolicy.CancelPrevious"/> the unfinished ones.
    /// </summary>
    public IReadOnlyList<JobCancellation> Cancellations { get; }

    /// <inheritdoc/>
    public override string ToString() => $"{nameof(OccurrenceDecision)} {Occurrence} ({Cancellations.Count} cancelled)";
}
