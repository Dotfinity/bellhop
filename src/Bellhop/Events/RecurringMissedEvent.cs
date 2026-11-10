namespace Bellhop.Events;

/// <summary>A recurring job's missed due instants, as <see cref="IJobEvents.OnRecurringMissed"/> hears of them.</summary>
public sealed class RecurringMissedEvent
{
    /// <summary>Gets the recurring job's name.</summary>
    public required string RecurringJobName { get; init; }

    /// <summary>Gets the due instants that were missed, oldest first.</summary>
    public required IReadOnlyList<DateTimeOffset> MissedInstants { get; init; }

    /// <summary>Gets the id of the node whose trigger recorded the miss, where the event is raised.</summary>
    public required string Node { get; init; }
}
