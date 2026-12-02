namespace Bellhop.Storage;

/// <summary>
/// A store that can lose its data under a running node, such as the Redis store after a flush or a restore from an older
/// copy, and pauses claims while it reconciles: it learns which node runs the worker, and when the worker has written
/// again what the node owns, its registration and the recurring jobs it declares, so it can end the pause.
/// </summary>
/// <remarks>Optional: the node looks for it on the store and skips it on a store without it.</remarks>
internal interface IReseedingStore
{
    /// <summary>
    /// The worker is about to start on this node: from now on the store detects a reset and writes the markers that
    /// reveal one. A store no worker runs on never does.
    /// </summary>
    void WorkerStarting();

    /// <summary>A heartbeat pass begins; returns its stamp, for <see cref="Reseeded"/>.</summary>
    long ReseedPassStarting();

    /// <summary>
    /// The pass stamped <paramref name="pass"/> recorded the node's heartbeat and reconciled the recurring jobs the node
    /// declares. The store ignores a pass that began before its latest reset or join.
    /// </summary>
    void Reseeded(long pass);
}
