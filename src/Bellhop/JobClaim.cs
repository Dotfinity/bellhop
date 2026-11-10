namespace Bellhop;

/// <summary>
/// What a worker node asks <see cref="IJobStore.ClaimJobAsync"/> for: the next enqueued job it can run, and the lease
/// it takes on it.
/// </summary>
/// <remarks>The node decides whether it has a free slot before it asks; the store decides which job, if any, it gets.</remarks>
public sealed class JobClaim
{
    /// <summary>Creates the request. The lists are copied.</summary>
    /// <param name="node">The id of the claiming node, recorded as the job's lease owner.</param>
    /// <param name="queues">The queues the node drains, in order.</param>
    /// <param name="names">The job names and aliases the node has handlers for.</param>
    /// <param name="leaseDuration">How long the claim lasts without a renewal.</param>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    /// <exception cref="ArgumentException">
    /// The node id, a queue or a name is not one every store can keep (see <see cref="NewJob"/>), or a list is empty.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="leaseDuration"/> is not positive.</exception>
    public JobClaim(string node, IReadOnlyList<string> queues, IReadOnlyCollection<string> names, TimeSpan leaseDuration)
    {
        JobTransition.RequireNode(node, nameof(node));
        ArgumentNullException.ThrowIfNull(queues);
        ArgumentNullException.ThrowIfNull(names);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(leaseDuration, TimeSpan.Zero);

        Node = node;
        Queues = Require(queues, NewJob.MaxQueueLength, "queue", nameof(queues)).ToArray();
        Names = Require(names, NewJob.MaxNameLength, "job name", nameof(names)).ToHashSet(StringComparer.Ordinal);
        LeaseDuration = leaseDuration;
    }

    /// <summary>Gets the id of the claiming node.</summary>
    public string Node { get; }

    /// <summary>Gets the queues the node drains, in order.</summary>
    public IReadOnlyList<string> Queues { get; }

    /// <summary>Gets the job names and aliases the node can run, compared ordinally.</summary>
    public IReadOnlySet<string> Names { get; }

    /// <summary>Gets how long the claim lasts without a renewal.</summary>
    public TimeSpan LeaseDuration { get; }

    private static IEnumerable<string> Require(IEnumerable<string> values, int maxLength, string what, string parameterName)
    {
        var any = false;
        foreach (var value in values)
        {
            any = true;
            var problem = value is null ? "It is null." : NewJob.FindIdentifierProblem(value, maxLength);
            if (problem is not null)
            {
                throw new ArgumentException($"A {what} is not valid. {problem}", parameterName);
            }

            yield return value!;
        }

        if (!any)
        {
            throw new ArgumentException($"At least one {what} is needed.", parameterName);
        }
    }
}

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
