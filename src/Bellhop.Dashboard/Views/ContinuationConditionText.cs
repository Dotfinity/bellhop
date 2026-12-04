using Bellhop.Jobs;

namespace Bellhop.Dashboard.Views;

/// <summary>Each continuation condition's name in the JSON API, a contract: camel case, written without reflection.</summary>
internal static class ContinuationConditionText
{
    public static string ToText(ContinuationCondition condition) => condition switch
    {
        ContinuationCondition.OnSuccess => "onSuccess",
        ContinuationCondition.OnFailure => "onFailure",
        ContinuationCondition.OnCompletion => "onCompletion",
        ContinuationCondition.OnBatchSucceeded => "onBatchSucceeded",
        ContinuationCondition.OnBatchCompleted => "onBatchCompleted",
        _ => throw new ArgumentOutOfRangeException(nameof(condition), condition, "The dashboard has no name for this continuation condition."),
    };
}
