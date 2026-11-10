namespace Bellhop;

/// <summary>A stored job as it was when it was read.</summary>
/// <remarks>A class, not a record, so that printing it never prints the payload.</remarks>
public sealed class JobInfo
{
    /// <summary>Gets the job's id.</summary>
    public required JobId Id { get; init; }

    /// <summary>Gets the job's stable name, the identity it is stored under.</summary>
    public required string Name { get; init; }

    /// <summary>Gets the job's state.</summary>
    public required JobState State { get; init; }

    /// <summary>Gets the queue the job is in.</summary>
    public required string Queue { get; init; }

    /// <summary>Gets the job's priority within its queue.</summary>
    public int Priority { get; init; }

    /// <summary>Gets the serialized job, a JSON document.</summary>
    public required string Payload { get; init; }

    /// <summary>Gets when the job was stored, by the store's clock.</summary>
    public required DateTimeOffset CreatedAt { get; init; }

    /// <summary>
    /// Gets the time the job was scheduled for, by the store's clock: kept after it is enqueued, and set even when that
    /// time had already passed when it was scheduled. Null for a job that was enqueued without a time.
    /// </summary>
    public DateTimeOffset? ScheduledAt { get; init; }

    /// <summary>Gets when a failed job is enqueued again, by the store's clock; null when it is not waiting for a retry.</summary>
    public DateTimeOffset? RetryAt { get; init; }
}
