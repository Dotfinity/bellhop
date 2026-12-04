using Bellhop.Storage;

namespace Bellhop.Dashboard.Views;

/// <summary>One attempt of a job, as <see cref="JobAttempts.From"/> reads it from the job's history.</summary>
/// <param name="Number">The attempt's number, as the store counted it when the attempt was claimed.</param>
/// <param name="Node">The node that ran it: the one that claimed it, or the one that ended it when its claim is not in the history.</param>
/// <param name="StartedAt">When it was claimed; null when its claim is not in the history.</param>
/// <param name="EndedAt">When it left processing; null while it runs, or when its end is not in the history.</param>
/// <param name="Outcome">How it ended, one of the <see cref="JobAttempts"/> outcome names.</param>
/// <param name="Reason">The reason of the transition that ended it; null when it has not ended.</param>
/// <param name="Failure">The exception it failed with; null when it did not fail with one.</param>
/// <param name="Detachment">Why its handler ran on after its node gave it up; null when it did not.</param>
internal sealed record JobAttempt(
    int Number,
    string Node,
    DateTimeOffset? StartedAt,
    DateTimeOffset? EndedAt,
    string Outcome,
    JobTransitionReason? Reason,
    JobFailure? Failure,
    AttemptDetachment? Detachment);
