namespace Bellhop;

/// <summary>
/// What a running worker node publishes with <see cref="IJobStore.RecordHeartbeatAsync"/>: that it is alive, and the
/// job names and aliases it has handlers for.
/// </summary>
public sealed class NodeHeartbeat
{
    /// <summary>Creates the heartbeat. The names are copied.</summary>
    /// <param name="node">The id of the node.</param>
    /// <param name="names">The job names and aliases the node has handlers for; empty when it has none.</param>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    /// <exception cref="ArgumentException">The node id or a name is not one every store can keep (see <see cref="NewJob"/>).</exception>
    public NodeHeartbeat(string node, IReadOnlyCollection<string> names)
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
    }

    /// <summary>Gets the id of the node.</summary>
    public string Node { get; }

    /// <summary>Gets the job names and aliases the node has handlers for, compared ordinally.</summary>
    public IReadOnlySet<string> Names { get; }
}

/// <summary>A worker node as the store records it: its latest heartbeat.</summary>
public sealed class NodeRecord
{
    /// <summary>Gets the id of the node.</summary>
    public required string Node { get; init; }

    /// <summary>Gets the job names and aliases the node had handlers for at its latest heartbeat.</summary>
    public required IReadOnlySet<string> Names { get; init; }

    /// <summary>Gets when the store recorded the node's latest heartbeat, by the store's clock.</summary>
    public required DateTimeOffset LastHeartbeatAt { get; init; }

    /// <summary>
    /// Whether the node still counts as alive at <paramref name="storeTime"/>: less than
    /// <paramref name="nodeLostAfter"/> has passed since its latest heartbeat. At exactly that much it is lost.
    /// </summary>
    /// <param name="storeTime">The store's current time.</param>
    /// <param name="nodeLostAfter">How long a node may go without a heartbeat before it is lost.</param>
    public bool IsAliveAt(DateTimeOffset storeTime, TimeSpan nodeLostAfter) => storeTime - LastHeartbeatAt < nodeLostAfter;
}
