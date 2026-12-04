using Bellhop.Jobs;

namespace Bellhop.Dashboard.Views;

/// <summary>Each job state's name in the JSON API, a contract: camel case, written and read without reflection.</summary>
internal static class JobStateText
{
    public static string ToText(JobState state) => state switch
    {
        JobState.Scheduled => "scheduled",
        JobState.Enqueued => "enqueued",
        JobState.Processing => "processing",
        JobState.Succeeded => "succeeded",
        JobState.Failed => "failed",
        JobState.DeadLettered => "deadLettered",
        JobState.Cancelled => "cancelled",
        JobState.Awaiting => "awaiting",
        JobState.Unroutable => "unroutable",
        _ => throw new ArgumentOutOfRangeException(nameof(state), state, "The dashboard has no name for this job state."),
    };

    /// <summary>The state a name written by <see cref="ToText"/> stands for, compared ordinally; false for any other text.</summary>
    public static bool TryParse(string text, out JobState state)
    {
        JobState? parsed = text switch
        {
            "scheduled" => JobState.Scheduled,
            "enqueued" => JobState.Enqueued,
            "processing" => JobState.Processing,
            "succeeded" => JobState.Succeeded,
            "failed" => JobState.Failed,
            "deadLettered" => JobState.DeadLettered,
            "cancelled" => JobState.Cancelled,
            "awaiting" => JobState.Awaiting,
            "unroutable" => JobState.Unroutable,
            _ => null,
        };
        state = parsed.GetValueOrDefault();
        return parsed is not null;
    }
}
