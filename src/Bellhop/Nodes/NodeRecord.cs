using System.Collections.ObjectModel;

namespace Bellhop.Nodes;

/// <summary>A worker node as the store records it: its latest heartbeat.</summary>
public sealed class NodeRecord
{
    /// <summary>Gets the id of the node.</summary>
    public required string Node { get; init; }

    /// <summary>Gets the job names and aliases the node had handlers for at its latest heartbeat.</summary>
    public required IReadOnlySet<string> Names { get; init; }

    /// <summary>
    /// Gets the recurring jobs the node declared in code or configuration at its latest heartbeat, by name, each with the hash of its
    /// definition.
    /// </summary>
    public IReadOnlyDictionary<string, string> RecurringJobs { get; init; } = ReadOnlyDictionary<string, string>.Empty;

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
