namespace Bellhop.Storage;

/// <summary>What <see cref="IJobStore.ClaimJobByIdAsync"/> did with a job: the claimed job, or why it claimed nothing.</summary>
public sealed class JobClaimById
{
    /// <summary>Creates the result of a claim that claimed the job.</summary>
    /// <param name="claimed">The claimed job with its lease token.</param>
    /// <exception cref="ArgumentNullException"><paramref name="claimed"/> is null.</exception>
    public JobClaimById(ClaimedJob claimed)
    {
        ArgumentNullException.ThrowIfNull(claimed);
        Outcome = JobClaimByIdOutcome.Claimed;
        Claimed = claimed;
    }

    /// <summary>Creates the result of a claim that claimed nothing.</summary>
    /// <param name="refusal">Why nothing was claimed.</param>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="refusal"/> is <see cref="JobClaimByIdOutcome.Claimed"/> or not a defined value.
    /// </exception>
    public JobClaimById(JobClaimByIdOutcome refusal)
    {
        if (refusal == JobClaimByIdOutcome.Claimed || !Enum.IsDefined(refusal))
        {
            throw new ArgumentOutOfRangeException(nameof(refusal), refusal, "The outcome is not a defined refusal.");
        }

        Outcome = refusal;
    }

    /// <summary>Gets what the call did.</summary>
    public JobClaimByIdOutcome Outcome { get; }

    /// <summary>Gets the claimed job with its lease token, exactly when <see cref="Outcome"/> is <see cref="JobClaimByIdOutcome.Claimed"/>.</summary>
    public ClaimedJob? Claimed { get; }

    /// <inheritdoc/>
    public override string ToString() =>
        Claimed is { } claimed ? $"{nameof(JobClaimById)} {claimed.Job.Id} ({Outcome})" : $"{nameof(JobClaimById)} ({Outcome})";
}
