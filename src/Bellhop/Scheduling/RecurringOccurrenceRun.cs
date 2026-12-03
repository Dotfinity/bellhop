using System.Globalization;
using Bellhop.Jobs;
using Bellhop.Storage;

namespace Bellhop.Scheduling;

/// <summary>
/// One of a recurring job's latest occurrences with what its job did, as
/// <see cref="IJobStore.GetLatestOccurrencesAsync"/> reads them: the outcome of a started occurrence and the run time of
/// its job's latest attempt, the one that produced that outcome.
/// </summary>
public sealed record RecurringOccurrenceRun
{
    /// <summary>Gets the occurrence, exactly as <see cref="IJobStore.GetOccurrencesAsync"/> gives it.</summary>
    public required RecurringOccurrence Occurrence { get; init; }

    /// <summary>
    /// Gets the state of the occurrence's job when it was read; null unless the occurrence is
    /// <see cref="RecurringOccurrenceState.Started"/> and its job is still stored, which retention or a delete ends.
    /// </summary>
    public JobState? JobState { get; init; }

    /// <summary>
    /// Gets when the job's latest attempt started: the time of the latest transition in its history, by the order they
    /// were recorded, that entered <see cref="Jobs.JobState.Processing"/>. Null when no attempt started or the job is
    /// not stored.
    /// </summary>
    /// <remarks>
    /// Only the latest attempt counts, so a retried job's earlier attempts and its waits between them are not part of
    /// the run time from this to <see cref="AttemptEndedAt"/>.
    /// </remarks>
    public DateTimeOffset? AttemptStartedAt { get; init; }

    /// <summary>
    /// Gets when the attempt that started at <see cref="AttemptStartedAt"/> ended: the time of the first transition
    /// after that start that left <see cref="Jobs.JobState.Processing"/>. Null while it still runs, when no attempt
    /// started, or when the job is not stored.
    /// </summary>
    public DateTimeOffset? AttemptEndedAt { get; init; }

    /// <summary>
    /// An occurrence with what its job did, read from the job's state and history as a store keeps them, for the stores
    /// that do not work it out in their query.
    /// </summary>
    /// <param name="occurrence">The occurrence.</param>
    /// <param name="jobState">The state of the occurrence's job; null when it has no job or the job is not stored.</param>
    /// <param name="history">The job's history in the order it was recorded; null when <paramref name="jobState"/> is.</param>
    internal static RecurringOccurrenceRun Of(RecurringOccurrence occurrence, JobState? jobState, IReadOnlyList<JobTransition>? history)
    {
        DateTimeOffset? started = null;
        DateTimeOffset? ended = null;
        if (history is not null)
        {
            var start = -1;
            for (var index = history.Count - 1; index >= 0; index--)
            {
                if (history[index].To == Jobs.JobState.Processing)
                {
                    start = index;
                    break;
                }
            }

            if (start >= 0)
            {
                started = history[start].At;
                for (var index = start + 1; index < history.Count; index++)
                {
                    if (history[index].From == Jobs.JobState.Processing)
                    {
                        ended = history[index].At;
                        break;
                    }
                }
            }
        }

        return new RecurringOccurrenceRun
        {
            Occurrence = occurrence,
            JobState = jobState,
            AttemptStartedAt = started,
            AttemptEndedAt = ended,
        };
    }

    /// <inheritdoc/>
    public override string ToString() =>
        string.Create(
            CultureInfo.InvariantCulture,
            $"{Occurrence}{(JobState is null ? string.Empty : $", job {JobState}")}{(AttemptStartedAt is null ? string.Empty : $", attempt from {AttemptStartedAt:O}")}{(AttemptEndedAt is null ? string.Empty : $" to {AttemptEndedAt:O}")}");
}
