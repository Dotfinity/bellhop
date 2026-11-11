namespace Bellhop.Jobs;

/// <summary>Where a stored job is in its life.</summary>
/// <remarks>
/// Stores keep the member's value, as a 32-bit integer, so a value never changes and a removed member's value is
/// never reused.
/// </remarks>
public enum JobState
{
    /// <summary>Waiting for its scheduledAt to pass, by the store's clock, before it is enqueued.</summary>
    Scheduled = 0,

    /// <summary>Waiting for a worker to claim it.</summary>
    Enqueued = 1,

    /// <summary>Claimed by a worker, which is running it.</summary>
    Processing = 2,

    /// <summary>Its handler returned.</summary>
    Succeeded = 3,

    /// <summary>An attempt failed; it is enqueued again once its retryAt has passed, by the store's clock.</summary>
    Failed = 4,

    /// <summary>It failed for the last time and will not run again unless it is requeued.</summary>
    DeadLettered = 5,

    /// <summary>It was cancelled and will not run again.</summary>
    Cancelled = 6,

    /// <summary>Waiting for the job or batch it continues.</summary>
    Awaiting = 7,

    /// <summary>
    /// It waited longer than UnroutableAfter while no live worker node had a handler for its name; it is enqueued again
    /// once a running worker node has one.
    /// </summary>
    Unroutable = 8,
}
