namespace Bellhop.Storage;

/// <summary>
/// The store the node runs on, once it is running. The client reaches the store only through it, so it never creates
/// the store itself, ahead of the node's start, or writes to one whose schema the node has not accepted.
/// </summary>
internal sealed class NodeStore
{
    private IJobStore? _store;

    public void Running(IJobStore store) => Volatile.Write(ref _store, store);

    /// <summary>Withdraws the store from a start that failed after the node was marked running.</summary>
    public void StartFailed() => Volatile.Write(ref _store, null);

    /// <summary>The store, or null while the node is not running.</summary>
    public IJobStore? Current => Volatile.Read(ref _store);

    /// <exception cref="InvalidOperationException">The node is not running.</exception>
    public IJobStore Get() =>
        Volatile.Read(ref _store) ?? throw new InvalidOperationException(
            "The Bellhop node is not running, so the client cannot reach the store yet. Jobs can be created once the " +
            "host has started; if the start failed, its log entry (NodeStartFailed) gives the reason.");
}
