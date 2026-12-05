using Bellhop.Redis.Server;

namespace Bellhop.Redis.Reset;

/// <summary>
/// Where the store stands, which <see cref="RedisGeneration"/> reads and switches between Ready and Reconciling under its
/// own lock, in the same step as the decision it takes on a script's read: <see cref="RedisReadiness"/>.
/// </summary>
/// <remarks>
/// The generation's lock is taken first and this one's inside it, so an implementation never calls back into the
/// generation while it holds a lock of its own.
/// </remarks>
internal interface IReconcilingState
{
    /// <summary>Where the store stands on the current connection.</summary>
    RedisStoreState State { get; }

    /// <summary>Ready becomes Reconciling; false, and nothing changes, from any other state.</summary>
    bool EnterReconciling();

    /// <summary>Reconciling becomes Ready again; false, and nothing changes, from any other state.</summary>
    bool LeaveReconciling();
}
