namespace Bellhop.Storage;

/// <summary>What an acknowledgement of a store reset did, and the recorded reset as it left it.</summary>
/// <param name="Outcome">What the call did.</param>
/// <param name="Reset">The reset the store records after the call; null exactly when it records none.</param>
internal sealed record StoreResetAcknowledgement(StoreResetAcknowledgementOutcome Outcome, StoreReset? Reset);
