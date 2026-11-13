namespace Bellhop.Storage;

/// <summary>
/// Why an attempt's handler kept running after its node no longer held the job's claim, so that it ran on outside the
/// node's concurrency limit. Its node does not stop it; whatever it returns or throws is not written.
/// </summary>
/// <remarks>
/// Stores keep the member's value, as a 32-bit integer, so a value never changes and a removed member's value is
/// never reused.
/// </remarks>
public enum AttemptDetachment
{
    /// <summary>
    /// The node abandoned the handler while it was still running: TimeoutGracePeriod after its timeout, or at shutdown,
    /// when the node handed the job back or marked it cancelled. How the attempt ended is the next transition.
    /// </summary>
    Abandoned = 0,

    /// <summary>
    /// The store refused the run's lease renewal while its handler was still running, because the lease token was no
    /// longer the job's current one or the job was no longer processing: the lease ended and the job was taken back.
    /// </summary>
    LeaseLost = 1,
}
