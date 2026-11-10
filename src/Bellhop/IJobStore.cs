namespace Bellhop;

/// <summary>
/// The contract every Bellhop store implements, and the only way the engine, the client and the dashboard reach
/// stored state. It includes the secondary index, <see cref="IJobIndex"/>, so a store implements this one interface.
/// </summary>
/// <remarks>
/// <para>
/// Every member is asynchronous and takes a <see cref="CancellationToken"/> last. Each member's documentation states
/// what it reads and changes, what it returns and what it does when it fails.
/// </para>
/// <para>
/// Unless a member says otherwise, a call makes its whole change or none, and calls from several threads or nodes at
/// once are safe. A store that cannot be reached throws its own exception and the caller decides whether to retry. A
/// call cancelled before it starts throws <see cref="OperationCanceledException"/> and changes nothing; one that fails
/// or is cancelled after it started may have made its change.
/// </para>
/// </remarks>
public interface IJobStore : IJobIndex
{
    /// <summary>
    /// Reads the store's clock: the time against which due times, claims and lease expiry are decided, rather than
    /// a node's clock. Changes nothing.
    /// </summary>
    /// <param name="ct">Cancels the call.</param>
    /// <returns>The store's current time, with a zero offset.</returns>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    Task<DateTimeOffset> GetUtcNowAsync(CancellationToken ct);
}
