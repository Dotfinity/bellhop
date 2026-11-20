namespace Bellhop.Scheduling;

/// <summary>Why an occurrence of a recurring job was skipped.</summary>
/// <remarks>Stores keep the member's value, so a value never changes and a removed member's value is never reused.</remarks>
public enum RecurringOccurrenceSkipReason
{
    /// <summary>
    /// The overlap policy is <see cref="OverlapPolicy.Skip"/>, and an earlier occurrence was waiting or its job had not
    /// finished.
    /// </summary>
    Overlap = 0,

    /// <summary>
    /// The overlap policy is <see cref="OverlapPolicy.Queue"/>, and as many occurrences as its
    /// <see cref="RecurringJobOptions.MaxQueuedOccurrences"/> were already waiting.
    /// </summary>
    QueueFull = 1,
}
