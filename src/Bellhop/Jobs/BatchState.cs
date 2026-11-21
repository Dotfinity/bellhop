namespace Bellhop.Jobs;

/// <summary>Where a batch (<see cref="IJobClient.CreateBatchAsync"/>) is in its life.</summary>
/// <remarks>
/// Stores keep the member's value, as a 32-bit integer, so a value never changes and a removed member's value is
/// never reused.
/// </remarks>
public enum BatchState
{
    /// <summary>A member it was created with has not finished yet.</summary>
    Open = 0,

    /// <summary>
    /// Every member it was created with has succeeded. Final: a member requeued afterwards and run again moves it no more
    /// and releases nothing a second time.
    /// </summary>
    Succeeded = 1,

    /// <summary>
    /// Every member it was created with has finished, and at least one did not succeed: it was dead-lettered, cancelled or
    /// deleted. Not final: once every member has succeeded, after requeues, the batch becomes
    /// <see cref="Succeeded"/>.
    /// </summary>
    Completed = 2,
}
