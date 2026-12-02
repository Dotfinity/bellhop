namespace Bellhop.Storage;

/// <summary>What <see cref="IResetRecordingStore.AcknowledgeResetAsync"/> did with the reset an operator named.</summary>
/// <remarks>Callers keep the member's value, so a value never changes and a removed one is never reused.</remarks>
internal enum StoreResetAcknowledgementOutcome
{
    /// <summary>The recorded reset was the one named and is now acknowledged.</summary>
    Acknowledged = 0,

    /// <summary>The recorded reset was the one named and had already been acknowledged; nothing changed.</summary>
    AlreadyAcknowledged = 1,

    /// <summary>The store records no reset; nothing changed.</summary>
    NoneRecorded = 2,

    /// <summary>
    /// The store records another reset, as when one was detected after the operator looked; nothing changed, so the
    /// operator can review that one before acknowledging it.
    /// </summary>
    AnotherRecorded = 3,
}
