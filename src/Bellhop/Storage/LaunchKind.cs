namespace Bellhop.Storage;

/// <summary>How an operator launched a job from the dashboard: what a recorded launch created.</summary>
/// <remarks>Stores keep the value as a number, so a value never changes and a removed one is never reused.</remarks>
public enum LaunchKind
{
    /// <summary>A job enqueued to run now; the launch names the job.</summary>
    RunNow = 0,

    /// <summary>A job scheduled for a later instant; the launch names the job.</summary>
    Schedule = 1,

    /// <summary>A recurring job added; the launch names the recurring job, not a job.</summary>
    Recurring = 2,
}
