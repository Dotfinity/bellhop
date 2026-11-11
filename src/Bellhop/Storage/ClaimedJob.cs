using Bellhop.Jobs;

namespace Bellhop.Storage;

/// <summary>A job that <see cref="IJobStore.ClaimJobAsync"/> claimed, with the lease token of the claim.</summary>
public sealed class ClaimedJob
{
    /// <summary>The longest lease token, in characters.</summary>
    public const int MaxLeaseTokenLength = 64;

    /// <summary>Creates the result.</summary>
    /// <param name="job">The job as the claim left it: processing, with its lease and attempt.</param>
    /// <param name="leaseToken">The token the claim issued; renewals and the completion present it.</param>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="leaseToken"/> is empty or longer than <see cref="MaxLeaseTokenLength"/>.</exception>
    public ClaimedJob(JobInfo job, string leaseToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        ArgumentException.ThrowIfNullOrEmpty(leaseToken);
        if (leaseToken.Length > MaxLeaseTokenLength)
        {
            throw new ArgumentException(
                $"The lease token is {leaseToken.Length} characters long; at most {MaxLeaseTokenLength} are allowed.", nameof(leaseToken));
        }

        Job = job;
        LeaseToken = leaseToken;
    }

    /// <summary>Gets the job as the claim left it.</summary>
    public JobInfo Job { get; }

    /// <summary>Gets the token the claim issued, opaque to everything but the store.</summary>
    public string LeaseToken { get; }

    /// <inheritdoc/>
    public override string ToString() => $"{nameof(ClaimedJob)} {Job.Id}";
}
