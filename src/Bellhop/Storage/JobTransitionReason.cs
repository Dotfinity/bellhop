using Bellhop.Execution;

namespace Bellhop.Storage;

/// <summary>Why a job changed state.</summary>
/// <remarks>Stores keep the member's name, so a member is never renamed.</remarks>
public enum JobTransitionReason
{
    /// <summary>The job was created, enqueued or scheduled.</summary>
    Created,

    /// <summary>The job's scheduled time or retry time passed, by the store's clock, so it was enqueued.</summary>
    Promoted,

    /// <summary>A worker claimed the job to run it.</summary>
    Claimed,

    /// <summary>The job's handler returned without an exception.</summary>
    Succeeded,

    /// <summary>
    /// The job waited longer than UnroutableAfter and no live worker node had a handler for its name, so it was
    /// parked; it was not failed, retried or deleted.
    /// </summary>
    Unroutable,

    /// <summary>A running worker node has a handler for the job's name, so the job left Unroutable and was enqueued.</summary>
    HandlerRegistered,

    /// <summary>
    /// An attempt failed: its handler or execution middleware threw, or could not be created or given the job. The job
    /// has attempts left and the retry policy allowed another, so it waits for its retryAt.
    /// </summary>
    Failed,

    /// <summary>An attempt failed, as for <see cref="Failed"/>, and it was the job's last, so the job was dead-lettered.</summary>
    AttemptsExhausted,

    /// <summary>An attempt failed with attempts left, and the <see cref="IRetryPolicy"/> declined another, so the job was dead-lettered.</summary>
    RetryDeclined,

    /// <summary>An attempt failed with a <see cref="PermanentJobFailureException"/>, so the job was dead-lettered without a retry.</summary>
    PermanentFailure,
}
