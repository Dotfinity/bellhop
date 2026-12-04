using Bellhop.Jobs;
using Bellhop.Storage;

namespace Bellhop.Dashboard.Views;

/// <summary>A job's attempts, read from its history: each starts when the job enters processing and ends when it leaves.</summary>
/// <remarks>The outcome names are part of the JSON API's contract.</remarks>
internal static class JobAttempts
{
    public const string Running = "running";
    public const string Succeeded = "succeeded";
    public const string Failed = "failed";
    public const string TimedOut = "timedOut";
    public const string Interrupted = "interrupted";
    public const string ReleasedAtShutdown = "releasedAtShutdown";
    public const string Cancelled = "cancelled";
    public const string Ended = "ended";

    /// <summary>
    /// The attempts in the history, oldest first. Never throws for a history that is not well formed: an end without a
    /// start, or a start without an end, still gives an attempt.
    /// </summary>
    /// <param name="history">The job's transitions, oldest first.</param>
    /// <param name="state">The job's state when it was read, which tells a running attempt from one whose end is missing.</param>
    public static List<JobAttempt> From(IReadOnlyList<JobTransition> history, JobState state)
    {
        var attempts = new List<JobAttempt>();
        var number = 0;
        JobTransition? start = null;
        var startNumber = 0;
        foreach (var transition in history)
        {
            if (transition.From == JobState.Processing)
            {
                if (start is null)
                {
                    startNumber = ++number;
                }

                attempts.Add(Ending(startNumber, start, transition));
                start = null;

                // The store takes back the attempt of a run released at shutdown, so the next claim counts it again.
                if (transition.Reason == JobTransitionReason.Shutdown && number > 0)
                {
                    number--;
                }
            }

            if (transition.Reason == JobTransitionReason.Requeued)
            {
                number = 0;
            }

            if (transition.To == JobState.Processing)
            {
                if (start is not null)
                {
                    attempts.Add(Unfinished(startNumber, start, Ended));
                }

                start = transition;
                startNumber = ++number;
            }
        }

        if (start is not null)
        {
            attempts.Add(Unfinished(startNumber, start, state == JobState.Processing ? Running : Ended));
        }

        return attempts;
    }

    private static JobAttempt Ending(int number, JobTransition? start, JobTransition end) =>
        new(number, start?.Node ?? end.Node, start?.At, end.At, Outcome(end.Reason), end.Reason, end.Failure, start?.Detachment);

    private static JobAttempt Unfinished(int number, JobTransition start, string outcome) =>
        new(number, start.Node, start.At, null, outcome, null, null, start.Detachment);

    // A lease that expired is recorded as Interrupted whether the job was enqueued again, dead-lettered or cancelled.
    private static string Outcome(JobTransitionReason reason) => reason switch
    {
        JobTransitionReason.Succeeded => Succeeded,
        JobTransitionReason.Failed
            or JobTransitionReason.AttemptsExhausted
            or JobTransitionReason.RetryDeclined
            or JobTransitionReason.PermanentFailure
            or JobTransitionReason.InlineFailure => Failed,
        JobTransitionReason.Timeout => TimedOut,
        JobTransitionReason.Interrupted => Interrupted,
        JobTransitionReason.Shutdown => ReleasedAtShutdown,
        JobTransitionReason.Cancelled => Cancelled,
        _ => Ended,
    };
}
