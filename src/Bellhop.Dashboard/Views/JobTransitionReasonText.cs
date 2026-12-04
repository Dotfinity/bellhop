using Bellhop.Storage;

namespace Bellhop.Dashboard.Views;

/// <summary>Each transition reason's name in the JSON API, a contract: camel case, written without reflection.</summary>
internal static class JobTransitionReasonText
{
    public static string ToText(JobTransitionReason reason) => reason switch
    {
        JobTransitionReason.Created => "created",
        JobTransitionReason.Promoted => "promoted",
        JobTransitionReason.Claimed => "claimed",
        JobTransitionReason.Succeeded => "succeeded",
        JobTransitionReason.Unroutable => "unroutable",
        JobTransitionReason.HandlerRegistered => "handlerRegistered",
        JobTransitionReason.Failed => "failed",
        JobTransitionReason.AttemptsExhausted => "attemptsExhausted",
        JobTransitionReason.RetryDeclined => "retryDeclined",
        JobTransitionReason.PermanentFailure => "permanentFailure",
        JobTransitionReason.Interrupted => "interrupted",
        JobTransitionReason.Timeout => "timeout",
        JobTransitionReason.Shutdown => "shutdown",
        JobTransitionReason.Cancelled => "cancelled",
        JobTransitionReason.Requeued => "requeued",
        JobTransitionReason.Superseded => "superseded",
        JobTransitionReason.InlineFailure => "inlineFailure",
        JobTransitionReason.ConditionNotMet => "conditionNotMet",
        JobTransitionReason.ParentCancelled => "parentCancelled",
        JobTransitionReason.ParentSucceeded => "parentSucceeded",
        JobTransitionReason.ParentDeadLettered => "parentDeadLettered",
        JobTransitionReason.ParentRemoved => "parentRemoved",
        JobTransitionReason.BatchSucceeded => "batchSucceeded",
        JobTransitionReason.BatchCompleted => "batchCompleted",
        JobTransitionReason.BatchRemoved => "batchRemoved",
        JobTransitionReason.DuplicateAfterReset => "duplicateAfterReset",
        JobTransitionReason.RecreatedAfterReset => "recreatedAfterReset",
        _ => throw new ArgumentOutOfRangeException(nameof(reason), reason, "The dashboard has no name for this transition reason."),
    };
}
