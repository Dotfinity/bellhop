namespace Bellhop.Storage;

/// <summary>
/// A store that records a reset of its data a node detected, such as the Redis store after a flush or a restore from an
/// older copy, and keeps it unacknowledged until an operator acknowledges it on the dashboard.
/// </summary>
/// <remarks>
/// Optional: the dashboard looks for it on the store, and treats a store without it as one that records no reset. The
/// store holds one record: a later reset replaces it, and an acknowledgement covers every reset recorded before it.
/// </remarks>
internal interface IResetRecordingStore
{
    /// <summary>The reset the store records, acknowledged or not; null when it records none.</summary>
    /// <param name="ct">Cancels the read.</param>
    Task<StoreReset?> ReadResetAsync(CancellationToken ct);

    /// <summary>
    /// Records the reset detected at <paramref name="resetAt"/>, the one the operator saw, as acknowledged; changes nothing
    /// when the store records another reset or none.
    /// </summary>
    /// <param name="resetAt">The reset's <see cref="StoreReset.ResetAt"/>, exactly as read.</param>
    /// <param name="ct">Cancels the call.</param>
    Task<StoreResetAcknowledgement> AcknowledgeResetAsync(DateTimeOffset resetAt, CancellationToken ct);
}
