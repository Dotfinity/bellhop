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
    /// <param name="waited">
    /// How long the job had been enqueued when the claim took it: the store's time of the claim minus when the job last
    /// entered <see cref="JobState.Enqueued"/>, the wait <see cref="IJobStore.GetSchedulingLagAsync"/> reports for
    /// the longest waiting job; <see cref="TimeSpan.Zero"/> when the store's clock went back meanwhile.
    /// </param>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="leaseToken"/> is empty or longer than <see cref="MaxLeaseTokenLength"/>.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="waited"/> is negative.</exception>
    public ClaimedJob(JobInfo job, string leaseToken, TimeSpan waited)
    {
        ArgumentNullException.ThrowIfNull(job);
        ArgumentException.ThrowIfNullOrEmpty(leaseToken);
        ArgumentOutOfRangeException.ThrowIfLessThan(waited, TimeSpan.Zero);
        if (leaseToken.Length > MaxLeaseTokenLength)
        {
            throw new ArgumentException(
                $"The lease token is {leaseToken.Length} characters long; at most {MaxLeaseTokenLength} are allowed.", nameof(leaseToken));
        }

        Job = job;
        LeaseToken = leaseToken;
        Waited = waited;
    }

    /// <summary>Gets the job as the claim left it.</summary>
    public JobInfo Job { get; }

    /// <summary>Gets the token the claim issued, opaque to everything but the store.</summary>
    public string LeaseToken { get; }

    /// <summary>Gets how long the job had been enqueued when the claim took it, by the store's clock.</summary>
    public TimeSpan Waited { get; }

    /// <inheritdoc/>
    public override string ToString() => $"{nameof(ClaimedJob)} {Job.Id}";
}
