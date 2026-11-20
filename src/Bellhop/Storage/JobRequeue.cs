using Bellhop.Jobs;

namespace Bellhop.Storage;

/// <summary>What <see cref="IJobStore.RequeueJobAsync"/> did with a job.</summary>
public sealed class JobRequeue
{
    /// <summary>Creates the result.</summary>
    /// <param name="job">The job as the call left it.</param>
    /// <param name="previousState">The job's state when the call found it.</param>
    /// <param name="outcome">What the call did.</param>
    /// <param name="keyHolderId">
    /// For <see cref="JobRequeueOutcome.KeyHeld"/>, the id of the active job that holds the job's unique key; null otherwise.
    /// </param>
    /// <exception cref="ArgumentNullException"><paramref name="job"/> is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="outcome"/> is not a defined value.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="keyHolderId"/> is missing for <see cref="JobRequeueOutcome.KeyHeld"/>, or given for another outcome.
    /// </exception>
    public JobRequeue(JobInfo job, JobState previousState, JobRequeueOutcome outcome, JobId? keyHolderId = null)
    {
        ArgumentNullException.ThrowIfNull(job);
        if (!Enum.IsDefined(outcome))
        {
            throw new ArgumentOutOfRangeException(nameof(outcome), outcome, "The outcome is not a defined value.");
        }

        if ((outcome == JobRequeueOutcome.KeyHeld) != (keyHolderId is not null))
        {
            throw new ArgumentException(
                $"The key holder's id is given exactly when the outcome is {nameof(JobRequeueOutcome.KeyHeld)}.", nameof(keyHolderId));
        }

        Job = job;
        PreviousState = previousState;
        Outcome = outcome;
        KeyHolderId = keyHolderId;
    }

    /// <summary>
    /// Gets the job as the call left it: <see cref="JobState.Enqueued"/> when it was requeued, otherwise unchanged.
    /// </summary>
    public JobInfo Job { get; }

    /// <summary>Gets the job's state when the call found it.</summary>
    public JobState PreviousState { get; }

    /// <summary>Gets what the call did.</summary>
    public JobRequeueOutcome Outcome { get; }

    /// <summary>Gets the id of the active job that holds the job's unique key, for <see cref="JobRequeueOutcome.KeyHeld"/>.</summary>
    public JobId? KeyHolderId { get; }

    /// <inheritdoc/>
    public override string ToString() => $"{nameof(JobRequeue)} {Job.Id} {PreviousState} -> {Job.State} ({Outcome})";

    /// <summary>Whether a job in <paramref name="state"/> is finished, so it can be requeued: succeeded, dead-lettered or cancelled.</summary>
    internal static bool IsFinished(JobState state) =>
        state is JobState.Succeeded or JobState.DeadLettered or JobState.Cancelled;

    /// <summary>Rejects a required state that is not a finished one, as every store does.</summary>
    internal static void RequireFinished(JobState? requiredState, string paramName)
    {
        if (requiredState is { } state && !IsFinished(state))
        {
            throw new ArgumentOutOfRangeException(
                paramName, state, "Only a succeeded, dead-lettered or cancelled job can be requeued, so the required state must be one of those.");
        }
    }
}
