namespace Bellhop.Storage;

/// <summary>
/// A reset of the store's data that a node detected and recorded in the store, such as a Redis flush: until an operator
/// acknowledges it, runtime state may have been lost unnoticed, and every node that uses the store reports Degraded.
/// </summary>
/// <param name="ResetAt">When the reset was detected, by the store's clock; it names the reset an acknowledgement is for.</param>
/// <param name="Acknowledged">Whether an operator acknowledged it.</param>
/// <param name="AcknowledgedAt">When it was acknowledged, by the store's clock; null while it is not.</param>
internal sealed record StoreReset(DateTimeOffset ResetAt, bool Acknowledged, DateTimeOffset? AcknowledgedAt);
