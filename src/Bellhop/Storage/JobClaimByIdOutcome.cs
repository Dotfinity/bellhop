namespace Bellhop.Storage;

/// <summary>What <see cref="IJobStore.ClaimJobByIdAsync"/> did with a job, or why it claimed nothing.</summary>
/// <remarks>
/// Stores and callers keep the member's value, so a value never changes and a removed one is never reused. When several
/// refusals hold, the call answers the first of <see cref="NotEnqueued"/>, <see cref="ProcessingControls"/>,
/// <see cref="ConcurrencyKeyHeld"/> and <see cref="RateLimitReached"/>.
/// </remarks>
public enum JobClaimByIdOutcome
{
    /// <summary>The job was claimed.</summary>
    Claimed = 0,

    /// <summary>
    /// Nothing was claimed: the store has no such job, or it is not <see cref="Jobs.JobState.Enqueued"/>, or the store
    /// could not take it without waiting for another call that holds it.
    /// </summary>
    NotEnqueued = 1,

    /// <summary>
    /// Nothing was claimed: the maintenance pause is on, or the job's queue is paused or already has as many jobs
    /// processing as its concurrency limit, or the store pauses every claim, as a Redis store does while it reconciles
    /// after a reset or until a worker node has initialised it.
    /// </summary>
    ProcessingControls = 2,

    /// <summary>
    /// Nothing was claimed: as many jobs with the job's concurrency key are processing, on any node and in any queue, as
    /// the key's Max.
    /// </summary>
    ConcurrencyKeyHeld = 3,

    /// <summary>
    /// Nothing was claimed: the job's rate-limit key has a rate limit, and as many starts with it as the limit lie in the
    /// current window.
    /// </summary>
    RateLimitReached = 4,
}
