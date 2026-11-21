using System.Collections.ObjectModel;
using Bellhop.Storage;

namespace Bellhop.Nodes;

/// <summary>
/// What a running worker node publishes with <see cref="IJobStore.RecordHeartbeatAsync"/>: that it is alive, the job
/// names and aliases it has handlers for, and the recurring jobs it declares in code or configuration.
/// </summary>
public sealed class NodeHeartbeat
{
    /// <summary>Creates the heartbeat. The names and recurring jobs are copied.</summary>
    /// <param name="node">The id of the node.</param>
    /// <param name="names">The job names and aliases the node has handlers for; empty when it has none.</param>
    /// <param name="recurringJobs">
    /// The names of the recurring jobs the node declares in code or configuration, each with the hash of its definition; null or
    /// empty when it declares none.
    /// </param>
    /// <exception cref="ArgumentNullException">The node id or the names are null.</exception>
    /// <exception cref="ArgumentException">
    /// The node id, a name, a recurring job's name or its hash is not one every store can keep (see <see cref="NewJob"/>).
    /// </exception>
    public NodeHeartbeat(string node, IReadOnlyCollection<string> names, IReadOnlyDictionary<string, string>? recurringJobs = null)
    {
        JobTransition.RequireNode(node, nameof(node));
        ArgumentNullException.ThrowIfNull(names);

        var copied = new HashSet<string>(StringComparer.Ordinal);
        foreach (var name in names)
        {
            var problem = name is null ? "It is null." : NewJob.FindIdentifierProblem(name, NewJob.MaxNameLength);
            if (problem is not null)
            {
                throw new ArgumentException($"A job name is not valid. {problem}", nameof(names));
            }

            copied.Add(name!);
        }

        Node = node;
        Names = copied;
        RecurringJobs = CopyRecurringJobs(recurringJobs);
    }

    /// <summary>Gets the id of the node.</summary>
    public string Node { get; }

    /// <summary>Gets the job names and aliases the node has handlers for, compared ordinally.</summary>
    public IReadOnlySet<string> Names { get; }

    /// <summary>Gets the recurring jobs the node declares in code or configuration, by name, each with the hash of its definition.</summary>
    public IReadOnlyDictionary<string, string> RecurringJobs { get; }

    private static ReadOnlyDictionary<string, string> CopyRecurringJobs(IReadOnlyDictionary<string, string>? recurringJobs)
    {
        if (recurringJobs is null || recurringJobs.Count == 0)
        {
            return ReadOnlyDictionary<string, string>.Empty;
        }

        var copied = new Dictionary<string, string>(recurringJobs.Count, StringComparer.Ordinal);
        foreach (var (name, hash) in recurringJobs)
        {
            var problem = NewJob.FindIdentifierProblem(name, NewJob.MaxNameLength)
                ?? (hash is null ? "Its hash is null." : NewJob.FindIdentifierProblem(hash, NewJob.MaxNameLength));
            if (problem is not null)
            {
                throw new ArgumentException($"The recurring job \"{name}\" cannot be published. {problem}", nameof(recurringJobs));
            }

            copied.Add(name, hash!);
        }

        return copied.AsReadOnly();
    }
}
