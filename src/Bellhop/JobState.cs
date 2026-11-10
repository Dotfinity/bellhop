namespace Bellhop;

/// <summary>Where a stored job is in its life.</summary>
public enum JobState
{
    /// <summary>Waiting for its scheduledAt to pass, by the store's clock, before it is enqueued.</summary>
    Scheduled,

    /// <summary>Waiting for a worker to claim it.</summary>
    Enqueued,

    /// <summary>Claimed by a worker, which is running it.</summary>
    Processing,

    /// <summary>Its handler returned.</summary>
    Succeeded,

    /// <summary>An attempt failed; it is enqueued again once its retryAt has passed, by the store's clock.</summary>
    Failed,

    /// <summary>It failed for the last time and will not run again unless it is requeued.</summary>
    DeadLettered,

    /// <summary>It was cancelled and will not run again.</summary>
    Cancelled,

    /// <summary>Waiting for the job or batch it continues.</summary>
    Awaiting,

    /// <summary>
    /// It waited longer than UnroutableAfter while no live worker node had a handler for its name; it is enqueued again
    /// once a running worker node has one.
    /// </summary>
    Unroutable,
}
