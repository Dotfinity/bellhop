using Bellhop.Scheduling;

namespace Bellhop.Events;

/// <summary>A recurring job's missed due instants, as <see cref="IJobEvents.OnRecurringMissed"/> hears of them.</summary>
public sealed class RecurringMissedEvent
{
    /// <summary>Gets the recurring job's name.</summary>
    public required string RecurringJobName { get; init; }

    /// <summary>
    /// Gets the record the store wrote of the miss: which instants were missed (the first, the last and how many) and how
    /// they were handled.
    /// </summary>
    public required RecurringMiss Miss { get; init; }

    /// <summary>Gets the id of the node whose write recorded the miss, where the event is raised.</summary>
    public required string Node { get; init; }
}
