using Bellhop.Storage;

namespace Bellhop.Nodes;

/// <summary>
/// A node of the store's namespace that was seen within a window, as <see cref="IJobStore.GetSeenNodePageAsync"/> reads
/// it: a worker node by its heartbeat, any running node by its metrics samples.
/// </summary>
public sealed class SeenNode
{
    /// <summary>Gets the id of the node.</summary>
    public required string Node { get; init; }

    /// <summary>
    /// Gets the node's record, whatever its heartbeat's age, when it has one that counts as the namespace's
    /// (<see cref="NodeRecord.BelongsTo"/>); null for a node that never sent a heartbeat, one without the worker.
    /// </summary>
    public NodeRecord? Record { get; init; }
}
