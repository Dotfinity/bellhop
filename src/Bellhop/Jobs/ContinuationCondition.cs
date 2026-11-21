namespace Bellhop.Jobs;

/// <summary>Which outcome of its parent releases a continuation (<see cref="IJobClient.ContinueWithAsync{TJob}"/>).</summary>
/// <remarks>
/// <para>
/// A parent's outcome is final once it has succeeded or been dead-lettered: a failed attempt that will be retried is
/// not one, so a continuation waits through its parent's retries. Cancelling a parent cancels every continuation it has,
/// whatever the condition, and so does a release that does not match the condition when the parent succeeds. A
/// continuation whose condition does not match a dead-lettered parent keeps awaiting, since the parent can still be
/// requeued and succeed.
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
}
