using Bellhop.Jobs;

namespace Bellhop.Storage;

/// <summary>What <see cref="IJobStore.CreateJobAsync"/> did with a job.</summary>
public sealed class JobCreation
{
    /// <summary>Creates the result.</summary>
    /// <param name="jobId">The new job's id, or the id of the active job that holds the unique key.</param>
    /// <param name="outcome">What the call did.</param>
    /// <exception cref="ArgumentNullException"><paramref name="jobId"/> is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="outcome"/> is not a defined value.</exception>
    public JobCreation(JobId jobId, JobCreationOutcome outcome)
    {
        ArgumentNullException.ThrowIfNull(jobId);
        if (!Enum.IsDefined(outcome))
        {
            throw new ArgumentOutOfRangeException(nameof(outcome), outcome, "The outcome is not a defined value.");
        }

        JobId = jobId;
        Outcome = outcome;
    }

    /// <summary>
    /// Gets the id of the job the call stored or, when <see cref="WasDuplicate"/> is true, of the active job that holds
    /// the unique key.
    /// </summary>
    public JobId JobId { get; }

    /// <summary>Gets what the call did.</summary>
    public JobCreationOutcome Outcome { get; }

    /// <summary>Gets whether an active job held the unique key, so the call stored no job.</summary>
    public bool WasDuplicate => Outcome != JobCreationOutcome.Created;

    /// <inheritdoc/>
    public override string ToString() => $"{nameof(JobCreation)} {JobId} {Outcome}";
}
