namespace Bellhop.Jobs;

/// <summary>
/// Which outcome of its parent releases a continuation (<see cref="IJobClient.ContinueWithAsync{TJob}"/>), or, for a
/// batch continuation, which outcome of its batch (<see cref="IJobClient.CreateBatchAsync"/>).
/// </summary>
/// <remarks>
/// <para>
/// A parent's outcome is final once it has succeeded or been dead-lettered: a failed attempt that will be retried is
/// not one, so a continuation waits through its parent's retries. Cancelling a parent cancels every continuation it has,
/// whatever the condition, and an OnFailure continuation is cancelled when its parent succeeds. An OnSuccess
/// continuation of a dead-lettered parent keeps awaiting, since the parent can still be requeued and succeed.
/// </para>
/// <para>
/// The batch conditions, OnBatchSucceeded and OnBatchCompleted, are given only with a batch, when it is created; a job's
/// continuation takes one of the first three. A batch continuation continues no job, so its parent id is null.
/// </para>
/// <para>
/// Stores keep the member's value, as a 32-bit integer, so a value never changes and a removed member's value is never
/// reused.
/// </para>
/// </remarks>
public enum ContinuationCondition
{
    /// <summary>Released when the parent succeeds; cancelled when the parent is cancelled.</summary>
    OnSuccess = 0,

    /// <summary>
    /// Released when the parent is dead-lettered; cancelled, with reason ConditionNotMet, when the parent succeeds, and
    /// when the parent is cancelled.
    /// </summary>
    OnFailure = 1,

    /// <summary>Released when the parent succeeds or is dead-lettered; cancelled when the parent is cancelled.</summary>
    OnCompletion = 2,

    /// <summary>
    /// A batch continuation (<see cref="IJobClient.CreateBatchAsync"/>): released when its batch succeeds, every member
    /// having succeeded, also when a completed batch is upgraded later. It keeps awaiting while its batch is completed.
    /// </summary>
    OnBatchSucceeded = 3,

    /// <summary>
    /// A batch continuation (<see cref="IJobClient.CreateBatchAsync"/>): released when its batch completes, every member
    /// having finished and at least one not succeeded, or when its batch succeeds, whichever comes first.
    /// </summary>
    OnBatchCompleted = 4,
}
