using Bellhop.Jobs;

namespace Bellhop.Storage;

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
    /// <param name="longRunningLimit">
    /// The most LongRunning jobs the node may have processing at once, at least 1; null when it has no separate limit.
    /// </param>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    /// <exception cref="ArgumentException">
    /// The node id, a queue or a name is not one every store can keep (see <see cref="NewJob"/>), or a list is empty.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="leaseDuration"/> is not positive, or <paramref name="longRunningLimit"/> is less than 1.
    /// </exception>
    public JobClaim(
        string node, IReadOnlyList<string> queues, IReadOnlyCollection<string> names, TimeSpan leaseDuration, int? longRunningLimit = null)
    {
        JobTransition.RequireNode(node, nameof(node));
        ArgumentNullException.ThrowIfNull(queues);
        ArgumentNullException.ThrowIfNull(names);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(leaseDuration, TimeSpan.Zero);
        if (longRunningLimit is { } limit)
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1, nameof(longRunningLimit));
        }

        Node = node;
        Queues = Require(queues, NewJob.MaxQueueLength, "queue", nameof(queues)).ToArray();
        Names = Require(names, NewJob.MaxNameLength, "job name", nameof(names)).ToHashSet(StringComparer.Ordinal);
        LeaseDuration = leaseDuration;
        LongRunningLimit = longRunningLimit;
    }

    private JobClaim(JobClaim claim, string[] queues)
    {
        Node = claim.Node;
        Queues = queues;
        Names = claim.Names;
        LeaseDuration = claim.LeaseDuration;
        LongRunningLimit = claim.LongRunningLimit;
    }

    /// <summary>Gets the id of the claiming node.</summary>
    public string Node { get; }

    /// <summary>Gets the queues the node drains, in order.</summary>
    public IReadOnlyList<string> Queues { get; }

    /// <summary>Gets the job names and aliases the node can run, compared ordinally.</summary>
    public IReadOnlySet<string> Names { get; }

    /// <summary>Gets how long the claim lasts without a renewal.</summary>
    public TimeSpan LeaseDuration { get; }

    /// <summary>
    /// Gets the most LongRunning jobs the node may have processing at once: the store skips a LongRunning job while
    /// that many jobs with <see cref="JobInfo.IsLongRunning"/> are processing with the node as their lease owner. Null
    /// when the node has no separate limit.
    /// </summary>
    public int? LongRunningLimit { get; }

    /// <summary>
    /// The same claim with its queues in another order, for a worker that orders them anew for each claim. Only the
    /// caller checks that the queues are the claim's own.
    /// </summary>
    internal JobClaim InQueueOrder(IReadOnlyList<string> queues) => new(this, [.. queues]);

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
