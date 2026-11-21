using Bellhop.Jobs;

namespace Bellhop.Storage;

/// <summary>
/// The rules every store and the client apply to batches, kept in one place so they cannot drift; the PostgreSQL store's
/// SQL encodes the same table.
/// </summary>
internal static class BatchRules
{
    /// <summary>
    /// Whether a job is a member of a batch rather than a batch continuation: both carry a batch id, and only a batch
    /// continuation has a condition.
    /// </summary>
    public static bool IsMember(string? batchId, ContinuationCondition? condition) => batchId is not null && condition is null;

    /// <summary>The state a batch is created in: open while it waits for a member, succeeded at once when it has none.</summary>
    public static BatchState StateAtCreation(int membersCreated) => membersCreated > 0 ? BatchState.Open : BatchState.Succeeded;

    /// <summary>
    /// The state a batch moves to once a write has moved or removed one of its members; null while it stays. A deleted or
    /// removed member is no longer stored and counts as finished and not succeeded, so a batch whose stored members all
    /// succeeded is still only completed when one was deleted.
    /// </summary>
    /// <param name="state">The batch's state before the write.</param>
    /// <param name="memberCount">How many members it was created with.</param>
    /// <param name="succeeded">How many of its stored members have succeeded.</param>
    /// <param name="unfinished">How many of its stored members have not succeeded, been dead-lettered or been cancelled.</param>
    public static BatchState? Evaluate(BatchState state, int memberCount, int succeeded, int unfinished) => state switch
    {
        BatchState.Succeeded => null,
        _ when unfinished > 0 => null,
        _ when succeeded == memberCount => BatchState.Succeeded,
        BatchState.Open => BatchState.Completed,
        _ => null,
    };

    /// <summary>Whether a member in the state counts as unfinished for <see cref="Evaluate"/>.</summary>
    public static bool IsUnfinished(JobState state) =>
        state is not (JobState.Succeeded or JobState.DeadLettered or JobState.Cancelled);

    /// <summary>
    /// What a batch in the state does to an awaiting batch continuation with the condition: the reason it is enqueued
    /// with; null while it keeps awaiting.
    /// </summary>
    public static JobTransitionReason? Release(BatchState state, ContinuationCondition condition) => (state, condition) switch
    {
        (BatchState.Succeeded, ContinuationCondition.OnBatchSucceeded or ContinuationCondition.OnBatchCompleted) => JobTransitionReason.BatchSucceeded,
        (BatchState.Completed, ContinuationCondition.OnBatchCompleted) => JobTransitionReason.BatchCompleted,
        _ => null,
    };
}
