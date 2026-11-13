namespace Bellhop.Scheduling;

/// <summary>How an occurrence of a recurring job ended; see <see cref="RecurringJobOutcome.Kind"/>.</summary>
public enum RecurringJobOutcomeKind
{
    /// <summary>The occurrence's job succeeded.</summary>
    Succeeded = 0,

    /// <summary>The occurrence's job failed for the last time and was dead-lettered.</summary>
    DeadLettered = 1,

    /// <summary>The occurrence's job was cancelled.</summary>
    Cancelled = 2,

    /// <summary>The occurrence was skipped, so it created no job that ran.</summary>
    Skipped = 3,
}
