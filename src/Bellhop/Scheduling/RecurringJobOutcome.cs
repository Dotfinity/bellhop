namespace Bellhop.Scheduling;

/// <summary>The outcome last recorded for a recurring job, as <see cref="IRecurringJobManager.GetLastOutcomeAsync"/> reads it.</summary>
public sealed record RecurringJobOutcome
{
    /// <summary>Gets how the occurrence ended.</summary>
    public required RecurringJobOutcomeKind Kind { get; init; }
}
