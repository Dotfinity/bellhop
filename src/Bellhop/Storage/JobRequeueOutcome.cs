namespace Bellhop.Storage;

/// <summary>What <see cref="IJobStore.RequeueJobAsync"/> did with a job.</summary>
/// <remarks>Stores and callers keep the member's value, so a value never changes and a removed one is never reused.</remarks>
public enum JobRequeueOutcome
{
    /// <summary>The job was enqueued again.</summary>
    Requeued = 0,

    /// <summary>The job was left unchanged: its state is not one the call may requeue it from.</summary>
    StateRefused = 1,

    /// <summary>
    /// The job was left unchanged, still finished: another active job holds its unique key, and requeuing it would have
    /// made a second active job with that key.
    /// </summary>
    KeyHeld = 2,
}
