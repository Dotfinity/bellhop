using Bellhop.Jobs;
using Bellhop.Storage;

namespace Bellhop.Scheduling;

/// <summary>
/// The outcome last recorded for a recurring job, as <see cref="IRecurringJobManager.GetLastOutcomeAsync"/> reads it:
/// how one of its occurrences ended, and which one.
/// </summary>
/// <remarks>
/// The store records an outcome when it happens, so the last outcome is the latest one recorded. Where several
/// occurrences' jobs run at once, under <see cref="OverlapPolicy.Allow"/> or <see cref="OverlapPolicy.CancelPrevious"/>,
/// it can be an earlier occurrence's, finished after a later one's; <see cref="OccurrenceId"/> says which it was.
/// </remarks>
public sealed record RecurringJobOutcome
{
    /// <summary>Gets how the occurrence ended.</summary>
    public required RecurringJobOutcomeKind Kind { get; init; }

    /// <summary>Gets the id of the occurrence that ended so, as <see cref="RecurringOccurrence.Id"/> has it.</summary>
    public required long OccurrenceId { get; init; }

    /// <summary>Gets the instant the occurrence was for, as <see cref="RecurringOccurrence.ScheduledFor"/> has it.</summary>
    public required DateTimeOffset ScheduledFor { get; init; }

    /// <summary>Gets the id of the occurrence's job that ended so; null when the occurrence was skipped.</summary>
    public JobId? JobId { get; init; }

    /// <summary>Gets why the occurrence was skipped; null unless <see cref="Kind"/> is <see cref="RecurringJobOutcomeKind.Skipped"/>.</summary>
    public RecurringOccurrenceSkipReason? SkipReason { get; init; }

    /// <summary>Gets when the outcome was recorded, by the store's clock, as <see cref="JobTransition.At"/> has it for a job.</summary>
    public required DateTimeOffset At { get; init; }
}
