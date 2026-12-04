using Bellhop.Jobs;

namespace Bellhop.Dashboard.Views;

/// <summary>Each batch state's name in the JSON API, a contract: camel case, written without reflection.</summary>
internal static class BatchStateText
{
    public static string ToText(BatchState state) => state switch
    {
        BatchState.Open => "open",
        BatchState.Succeeded => "succeeded",
        BatchState.Completed => "completed",
        _ => throw new ArgumentOutOfRangeException(nameof(state), state, "The dashboard has no name for this batch state."),
    };
}
