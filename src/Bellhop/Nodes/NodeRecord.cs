using System.Collections.ObjectModel;
using Bellhop.Notifications;

namespace Bellhop.Nodes;

/// <summary>A worker node as the store records it: its latest heartbeat.</summary>
public sealed class NodeRecord
{
    /// <summary>
    /// How long a store keeps a record after its latest heartbeat: the longest NodeLostAfter an evaluation of a rule that
    /// watches nodes may give, and a day for that evaluation to come.
    /// </summary>
    internal static readonly TimeSpan KeptFor = NotificationRule.MaxDuration + TimeSpan.FromDays(1);

    /// <summary>The most old records one heartbeat removes from a SQL store; the next heartbeats remove the rest.</summary>
    internal const int RemovedPerHeartbeat = 500;

    /// <summary>Gets the id of the node.</summary>
    public required string Node { get; init; }

    /// <summary>Gets the job names and aliases the node had handlers for at its latest heartbeat.</summary>
    public required IReadOnlySet<string> Names { get; init; }

    /// <summary>
    /// Gets the recurring jobs the node declared in code or configuration at its latest heartbeat, by name, each with the hash of its
    /// definition.
    /// </summary>
    public IReadOnlyDictionary<string, string> RecurringJobs { get; init; } = ReadOnlyDictionary<string, string>.Empty;

    /// <summary>
    /// Gets the namespace the node works in (<see cref="BellhopOptions.Namespace"/>), or null for a node of a release
    /// that records none, which works in every namespace at once: such a node counts as the default namespace's.
    /// </summary>
    public string? Namespace { get; init; }

    /// <summary>Gets when the store recorded the node's latest heartbeat, by the store's clock.</summary>
    public required DateTimeOffset LastHeartbeatAt { get; init; }

    /// <summary>
    /// Gets when the node recorded that it stopped cleanly, by the store's clock, after its latest heartbeat; null while
    /// it has not, and for a node of a release that records no stop. A node that stopped cleanly is not reported lost.
    /// </summary>
    public DateTimeOffset? StoppedAt { get; init; }

    /// <summary>
    /// Whether the node still counts as alive at <paramref name="storeTime"/>: less than
    /// <paramref name="nodeLostAfter"/> has passed since its latest heartbeat. At exactly that much it is lost.
    /// </summary>
    /// <param name="storeTime">The store's current time.</param>
    /// <param name="nodeLostAfter">How long a node may go without a heartbeat before it is lost.</param>
    public bool IsAliveAt(DateTimeOffset storeTime, TimeSpan nodeLostAfter) => storeTime - LastHeartbeatAt < nodeLostAfter;

    /// <summary>
    /// Whether the node counts as one of <paramref name="namespaceName"/>'s: its namespace is that one, or it records none
    /// and that one is the default.
    /// </summary>
    /// <param name="namespaceName">The namespace.</param>
    public bool BelongsTo(string namespaceName) =>
        Namespace is null
            ? string.Equals(namespaceName, Storage.StoreNamespace.Default, StringComparison.Ordinal)
            : string.Equals(Namespace, namespaceName, StringComparison.Ordinal);
}
