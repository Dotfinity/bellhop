using Bellhop.Jobs;

namespace Bellhop.Storage;

/// <summary>
/// What <see cref="IJobStore.CreateJobAsync"/>, <see cref="IJobStore.CreateContinuationAsync"/> or one step of
/// <see cref="IJobStore.CreateChainAsync"/> did with a job.
/// </summary>
public sealed class JobCreation
{
    /// <summary>Creates the result.</summary>
    /// <param name="jobId">The new job's id, or the id of the active job that holds the unique key.</param>
    /// <param name="outcome">What the call did.</param>
    /// <param name="state">
    /// The state the job was stored in, for <see cref="JobCreationOutcome.Created"/>; null when it is not reported, and
    /// for the other outcomes.
    /// </param>
    /// <exception cref="ArgumentNullException"><paramref name="jobId"/> is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="outcome"/> or <paramref name="state"/> is not a defined value.
    /// </exception>
    /// <exception cref="ArgumentException"><paramref name="state"/> is given for an outcome other than Created.</exception>
    public JobCreation(JobId jobId, JobCreationOutcome outcome, JobState? state = null)
    {
        ArgumentNullException.ThrowIfNull(jobId);
        if (!Enum.IsDefined(outcome))
        {
            throw new ArgumentOutOfRangeException(nameof(outcome), outcome, "The outcome is not a defined value.");
        }

        if (state is { } given && !Enum.IsDefined(given))
        {
            throw new ArgumentOutOfRangeException(nameof(state), given, "The state is not a defined value.");
        }

        if (state is not null && outcome != JobCreationOutcome.Created)
        {
            throw new ArgumentException(
                $"The state is given only for a job the call stored, whose outcome is {nameof(JobCreationOutcome.Created)}.", nameof(state));
        }

        JobId = jobId;
        Outcome = outcome;
        State = state;
    }

    /// <summary>
    /// Gets the id of the job the call stored or, when <see cref="WasDuplicate"/> is true, of the active job that holds
    /// the unique key.
    /// </summary>
    public JobId JobId { get; }

    /// <summary>Gets what the call did.</summary>
    public JobCreationOutcome Outcome { get; }

    /// <summary>
    /// Gets the state the call stored the job in. <see cref="IJobStore.CreateContinuationAsync"/> and
    /// <see cref="IJobStore.CreateChainAsync"/> always report it for a stored job, since a continuation's state depends on
    /// its parent's; null for a job the call did not store, and when <see cref="IJobStore.CreateJobAsync"/> does not report it.
    /// </summary>
    public JobState? State { get; }

    /// <summary>Gets whether an active job held the unique key, so the call stored no job.</summary>
    public bool WasDuplicate => Outcome != JobCreationOutcome.Created;

    /// <summary>
    /// The answer for a job whose unique key <paramref name="holder"/> holds. Every store takes it from here, so a job
    /// under <see cref="DuplicatePolicy.Error"/> fails its whole call the same way everywhere.
    /// </summary>
    /// <exception cref="DuplicateJobException">The job's policy is <see cref="DuplicatePolicy.Error"/>.</exception>
    internal static JobCreation DuplicateOf(NewJob job, JobId holder) =>
        job.DuplicatePolicy == DuplicatePolicy.Error
            ? throw new DuplicateJobException(job.Name, job.UniqueKey!, holder)
            : new JobCreation(holder, JobCreationOutcome.Duplicate);

    /// <inheritdoc/>
    public override string ToString() => $"{nameof(JobCreation)} {JobId} {Outcome}{(State is { } state ? $" {state}" : string.Empty)}";
}
