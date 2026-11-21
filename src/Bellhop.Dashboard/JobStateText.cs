using Bellhop.Jobs;

namespace Bellhop.Dashboard;

/// <summary>Each job state's name in the JSON API, a contract (TECH-92): camel case, written without reflection.</summary>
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
}
