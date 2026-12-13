using Bellhop.Jobs;

namespace Bellhop.Storage;

/// <summary>The rules every store and the client apply to continuations, kept in one place so they cannot drift.</summary>
internal static class ContinuationRules
{
    /// <summary>
    /// What a parent's state does to a continuation with the condition: the state it moves to and the reason; null while
    /// the continuation keeps awaiting, for a parent that has not finished, or a dead-lettered one under OnSuccess.
    /// </summary>
    public static (JobState State, JobTransitionReason Reason)? Resolve(JobState parentState, ContinuationCondition condition) =>
        (parentState, condition) switch
        {
            (JobState.Succeeded, ContinuationCondition.OnFailure) => (JobState.Cancelled, JobTransitionReason.ConditionNotMet),
            (JobState.Succeeded, _) => (JobState.Enqueued, JobTransitionReason.ParentSucceeded),
            (JobState.DeadLettered, ContinuationCondition.OnSuccess) => null,
            (JobState.DeadLettered, _) => (JobState.Enqueued, JobTransitionReason.ParentDeadLettered),
            (JobState.Cancelled, _) => (JobState.Cancelled, JobTransitionReason.ParentCancelled),
            _ => null,
        };

    /// <summary>
    /// Whether the condition is one a single job's outcome decides. Checked by name rather than by Enum.IsDefined, so a
    /// condition added later for batches is still refused here.
    /// </summary>
    public static bool IsJobCondition(ContinuationCondition condition) =>
        condition is ContinuationCondition.OnSuccess or ContinuationCondition.OnFailure or ContinuationCondition.OnCompletion;

    /// <summary>Whether the condition is one a batch's outcome decides, checked by name as <see cref="IsJobCondition"/> is.</summary>
    public static bool IsBatchCondition(ContinuationCondition condition) =>
        condition is ContinuationCondition.OnBatchSucceeded or ContinuationCondition.OnBatchCompleted;

    /// <summary>Requires one of the two conditions a batch's outcome can decide.</summary>
    /// <exception cref="ArgumentOutOfRangeException">It is another value.</exception>
    public static void RequireBatchCondition(ContinuationCondition condition, string paramName)
    {
        if (!IsBatchCondition(condition))
        {
            throw new ArgumentOutOfRangeException(paramName, condition, "The condition is not OnBatchSucceeded or OnBatchCompleted.");
        }
    }

    /// <summary>Requires one of the three conditions a single parent's outcome can decide.</summary>
    /// <exception cref="ArgumentOutOfRangeException">It is another value.</exception>
    public static void RequireJobCondition(ContinuationCondition condition, string paramName)
    {
        if (!IsJobCondition(condition))
        {
            throw new ArgumentOutOfRangeException(paramName, condition, "The condition is not OnSuccess, OnFailure or OnCompletion.");
        }
    }

    /// <summary>
    /// What a store write resolved: the continuations and the batches it moved, or <see cref="ResolvedContinuations.None"/>
    /// when it moved neither.
    /// </summary>
    public static ResolvedContinuations ToResolved(IEnumerable<JobInfo> jobs, IReadOnlyList<BatchInfo>? batches = null)
    {
        var list = jobs.ToList();
        return list.Count == 0 && batches is not { Count: > 0 } ? ResolvedContinuations.None : new ResolvedContinuations(list, batches);
    }

    /// <summary>
    /// Requires a continuation, chain step or batch member to have no time and no delay: it runs when its parent's or its
    /// batch's outcome releases it, or, for a member, at once.
    /// </summary>
    /// <exception cref="ArgumentException">It has one.</exception>
    public static void RequireNoTime(NewJob job, string paramName)
    {
        if (job.ScheduledAt is not null || job.Delay is not null)
        {
            throw new ArgumentException(
                "A continuation, a chain step or a batch member has no time and no delay: its parent's or its batch's outcome, its " +
                "place in the chain, or its batch's creation decides when it runs.",
                paramName);
        }
    }
}
