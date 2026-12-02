using Bellhop.Execution;

namespace Bellhop.Storage;

/// <summary>Why a job changed state.</summary>
/// <remarks>
/// Stores keep the member's value, as a 32-bit integer, so a value never changes and a removed member's value is
/// never reused.
/// </remarks>
public enum JobTransitionReason
{
    /// <summary>The job was created, enqueued or scheduled.</summary>
    Created = 0,

    /// <summary>The job's scheduled time or retry time passed, by the store's clock, so it was enqueued.</summary>
    Promoted = 1,

    /// <summary>A worker claimed the job to run it.</summary>
    Claimed = 2,

    /// <summary>The job's handler returned without an exception.</summary>
    Succeeded = 3,

    /// <summary>
    /// The job waited longer than UnroutableAfter and no live worker node had a handler for its name, so it was
    /// parked; it was not failed, retried or deleted.
    /// </summary>
    Unroutable = 4,

    /// <summary>A running worker node has a handler for the job's name, so the job left Unroutable and was enqueued.</summary>
    HandlerRegistered = 5,

    /// <summary>
    /// An attempt failed: its handler or execution middleware threw, or could not be created or given the job. The job
    /// has attempts left and the retry policy allowed another, so it waits for its retryAt.
    /// </summary>
    Failed = 6,

    /// <summary>An attempt failed, as for <see cref="Failed"/>, and it was the job's last, so the job was dead-lettered.</summary>
    AttemptsExhausted = 7,

    /// <summary>An attempt failed with attempts left, and the <see cref="IRetryPolicy"/> declined another, so the job was dead-lettered.</summary>
    RetryDeclined = 8,

    /// <summary>An attempt failed with a <see cref="PermanentJobFailureException"/>, so the job was dead-lettered without a retry.</summary>
    PermanentFailure = 9,

    /// <summary>
    /// The job's lease ended, by the store's clock, while it was processing, so its run was taken to be lost: a crashed,
    /// partitioned or stalled node. The attempt stays counted; the job was enqueued again, or dead-lettered when it was
    /// the job's last attempt.
    /// </summary>
    Interrupted = 10,

    /// <summary>
    /// An attempt ran longer than the job's timeout, and its handler was still running TimeoutGracePeriod after its token
    /// was signalled, so it was abandoned, or it threw OperationCanceledException within that time. The job waits for
    /// its retryAt when it has attempts left and the retry policy allowed another, and was dead-lettered otherwise.
    /// </summary>
    Timeout = 11,

    /// <summary>
    /// The node running the job shut down, and the job's handler was still running ShutdownTimeout after the host
    /// stopped, or ended by throwing OperationCanceledException once its token was cancelled for the shutdown. The node
    /// released the lease and took back the attempt, since the shutdown was not the job's fault, so the job was enqueued
    /// again with the attempt not counted, and any node can claim it at once.
    /// </summary>
    Shutdown = 12,

    /// <summary>
    /// The job was cancelled. Either an application or operator cancelled it while it was not processing, or its
    /// cancellation was requested while it was processing and its run then ended: its handler threw
    /// OperationCanceledException, threw another exception that would have been retried, was still running
    /// TimeoutGracePeriod after its timeout, or was still running when its node shut down. A job whose lease ended while
    /// its cancellation was requested is recorded with <see cref="Interrupted"/> instead.
    /// </summary>
    Cancelled = 13,

    /// <summary>
    /// An application or operator requeued the finished job, one at a time or in bulk: it was enqueued again with its
    /// attempt number at zero and its cancellation request cleared, keeping its earlier history.
    /// </summary>
    Requeued = 14,

    /// <summary>
    /// The job was an earlier occurrence's job of a recurring job and was Unroutable when a newer occurrence of that
    /// recurring job started, so it was cancelled: once a worker with its handler runs, only the newer job runs. Trigger
    /// the recurring job again to run it once more.
    /// </summary>
    Superseded = 15,

    /// <summary>
    /// An attempt that Inline execution ran in the call that enqueued the job, or in a test harness's drain, failed with
    /// attempts left. Inline execution runs a job once and never retries it, so the job was dead-lettered.
    /// </summary>
    InlineFailure = 16,

    /// <summary>
    /// The job is an OnFailure continuation and its parent succeeded, so its condition can no longer be met and it was
    /// cancelled, when the parent succeeded or, for a parent that had already succeeded, when it was added.
    /// </summary>
    ConditionNotMet = 17,

    /// <summary>
    /// The job is a continuation and its parent was cancelled, directly or because a job further up the chain was, so it
    /// was cancelled with it, whatever its condition: when the parent was cancelled or, for a parent already cancelled,
    /// when it was added. Requeuing the parent does not bring it back.
    /// </summary>
    ParentCancelled = 18,

    /// <summary>
    /// The job is an OnSuccess or OnCompletion continuation and its parent succeeded, so it was enqueued: when the parent
    /// succeeded or, for a parent that had already succeeded, when it was added.
    /// </summary>
    ParentSucceeded = 19,

    /// <summary>
    /// The job is an OnFailure or OnCompletion continuation and its parent was dead-lettered, so it was enqueued: when the
    /// parent was dead-lettered or, for a parent already dead-lettered, when it was added.
    /// </summary>
    ParentDeadLettered = 20,

    /// <summary>
    /// The job is a continuation that was awaiting its parent, and the parent was deleted, removed by retention, or removed
    /// together with its batch, so it was cancelled: nothing it waits for is left to release it.
    /// </summary>
    ParentRemoved = 21,

    /// <summary>
    /// The job is an OnBatchSucceeded or OnBatchCompleted continuation and its batch succeeded, every member having
    /// succeeded, so it was enqueued: when the batch succeeded or, for a batch none of whose members was created, when the
    /// batch was created.
    /// </summary>
    BatchSucceeded = 22,

    /// <summary>
    /// The job is an OnBatchCompleted continuation and its batch completed, every member having finished and at least one
    /// not succeeded, so it was enqueued.
    /// </summary>
    BatchCompleted = 23,

    /// <summary>
    /// The job is a batch continuation that was awaiting its batch, and the batch was removed by retention, so it was
    /// cancelled: an OnBatchSucceeded continuation of a batch that stayed completed.
    /// </summary>
    BatchRemoved = 24,

    /// <summary>
    /// The job took the unique key of a running job whose record a Redis store reset erased, and that run's record was
    /// re-created with the key, so the job was cancelled in the same write: it was created while claims were paused after
    /// the reset and never ran. Enqueue it again once the running job has finished if it is still wanted.
    /// </summary>
    DuplicateAfterReset = 25,

    /// <summary>
    /// A run finished after a Redis store reset had erased its job's record, so the store wrote a minimal record of the
    /// outcome instead: the job's id, name, outcome and node, and what the claim read of it. A failure is dead-lettered
    /// rather than retried, and a success's result, continuations and batch are not kept.
    /// </summary>
    RecreatedAfterReset = 26,
}
