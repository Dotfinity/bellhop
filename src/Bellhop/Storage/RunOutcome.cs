using Bellhop.Jobs;

namespace Bellhop.Storage;

/// <summary>
/// How a claimed job's run ended, for <see cref="IJobStore.EndRunAsync"/>: it succeeded, failed, was cancelled, or is
/// handed back unfinished. The arguments are checked here, so a store can rely on them.
/// </summary>
public sealed class RunOutcome
{
    private RunOutcome(JobState state, JobTransitionReason reason, IReadOnlyDictionary<string, string>? parameters)
    {
        StoreArguments.RequireParameters(parameters, nameof(parameters));
        State = state;
        Reason = reason;
        Parameters = parameters is null ? null : new Dictionary<string, string>(parameters, StringComparer.Ordinal).AsReadOnly();
    }

    /// <summary>
    /// The run was interrupted by its node's shutdown and its attempt isn't counted: the job is enqueued again, behind the
    /// waiting jobs of its priority.
    /// </summary>
    public static RunOutcome HandedBack { get; } = new(JobState.Enqueued, JobTransitionReason.Shutdown, parameters: null);

    /// <summary>
    /// Gets the state the run leaves the job in: Succeeded, Failed (it is retried), DeadLettered, Cancelled, or Enqueued
    /// (it is handed back).
    /// </summary>
    public JobState State { get; }

    /// <summary>Gets the reason recorded with the transition.</summary>
    public JobTransitionReason Reason { get; }

    /// <summary>Gets the parameters that replace the job's; null = the job keeps its own.</summary>
    public IReadOnlyDictionary<string, string>? Parameters { get; }

    /// <summary>Gets the run's result, or the mark that it was dropped for size; null = none. Only a success has one.</summary>
    public StoredResult? Result { get; private init; }

    /// <summary>Gets the exception the attempt failed with; null = none.</summary>
    public JobFailure? Failure { get; private init; }

    /// <summary>Gets how long after the store's time the job is due again; null unless <see cref="State"/> is Failed.</summary>
    public TimeSpan? RetryDelay { get; private init; }

    /// <summary>
    /// Gets whether a cancellation requested before the run ended takes precedence, so the store ends the run with
    /// <see cref="AsCancelled"/> instead: true for a retry, a timeout and a run handed back. A success stays a success, and a
    /// job dead-lettered for another reason stays dead-lettered.
    /// </summary>
    public bool YieldsToCancellation => State is JobState.Failed or JobState.Enqueued || Reason == JobTransitionReason.Timeout;

    /// <summary>The run succeeded.</summary>
    /// <param name="parameters">The job's parameters as the run left them; null = unchanged.</param>
    /// <param name="result">The run's result, or the mark that it was dropped for size; null = none.</param>
    /// <returns>The outcome.</returns>
    /// <exception cref="ArgumentException">A parameter's key or value is not one every store can keep.</exception>
    public static RunOutcome Succeeded(IReadOnlyDictionary<string, string>? parameters = null, StoredResult? result = null) =>
        new(JobState.Succeeded, JobTransitionReason.Succeeded, parameters) { Result = result };

    /// <summary>The run's attempt failed: the job is retried after a delay, or dead-lettered.</summary>
    /// <param name="failure">The exception the attempt failed with.</param>
    /// <param name="retryDelay">How long after the store's time the job is due again; null = dead-letter it.</param>
    /// <param name="reason">
    /// <see cref="JobTransitionReason.Failed"/> for a retry, or why the job is dead-lettered:
    /// <see cref="JobTransitionReason.AttemptsExhausted"/>, <see cref="JobTransitionReason.RetryDeclined"/>,
    /// <see cref="JobTransitionReason.PermanentFailure"/> or <see cref="JobTransitionReason.InlineFailure"/>.
    /// <see cref="JobTransitionReason.Timeout"/> for an attempt that timed out, retried or not.
    /// </param>
    /// <param name="parameters">The job's parameters as the run left them; null = unchanged.</param>
    /// <returns>The outcome.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="failure"/> is null.</exception>
    /// <exception cref="ArgumentException">A parameter's key or value is not one every store can keep.</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="retryDelay"/> is negative, or <paramref name="reason"/> is not one that ends a failed attempt.
    /// </exception>
    public static RunOutcome Failed(
        JobFailure failure, TimeSpan? retryDelay, JobTransitionReason reason, IReadOnlyDictionary<string, string>? parameters = null)
    {
        ArgumentNullException.ThrowIfNull(failure);
        if (retryDelay < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(retryDelay), retryDelay, "A retry delay must not be negative.");
        }

        if (reason is not (JobTransitionReason.Failed or JobTransitionReason.AttemptsExhausted or JobTransitionReason.RetryDeclined
            or JobTransitionReason.PermanentFailure or JobTransitionReason.Timeout or JobTransitionReason.InlineFailure))
        {
            throw new ArgumentOutOfRangeException(nameof(reason), reason, "The reason is not one that ends a failed attempt.");
        }

        return new(retryDelay is null ? JobState.DeadLettered : JobState.Failed, reason, parameters) { Failure = failure, RetryDelay = retryDelay };
    }

    /// <summary>The run ended because the job's cancellation was requested.</summary>
    /// <param name="failure">
    /// The exception the attempt failed with, when it threw one other than OperationCanceledException or timed out; null = none.
    /// </param>
    /// <param name="parameters">The job's parameters as the run left them; null = unchanged.</param>
    /// <returns>The outcome.</returns>
    /// <exception cref="ArgumentException">A parameter's key or value is not one every store can keep.</exception>
    public static RunOutcome Cancelled(JobFailure? failure = null, IReadOnlyDictionary<string, string>? parameters = null) =>
        new(JobState.Cancelled, JobTransitionReason.Cancelled, parameters) { Failure = failure };

    /// <summary>This outcome as the cancellation that takes precedence over it, with its failure and parameters.</summary>
    /// <returns>The outcome the store writes when <see cref="YieldsToCancellation"/> is true and cancellation was requested.</returns>
    public RunOutcome AsCancelled() => Cancelled(Failure, Parameters);

    /// <summary>Returns the state and reason, never a parameter or the result.</summary>
    /// <returns>The outcome's description.</returns>
    public override string ToString() => $"{nameof(RunOutcome)} {State} ({Reason})";
}
