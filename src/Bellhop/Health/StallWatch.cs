namespace Bellhop.Health;

/// <summary>
/// The failed passes in a row of one of the worker's loops whose store calls keep jobs moving: once there are
/// <see cref="StalledAfterFailedPasses"/>, the loop is stalling processing.
/// </summary>
/// <remarks>Thread-safe: the loop reports while the health check reads.</remarks>
internal sealed class StallWatch(string activity)
{
    /// <summary>
    /// The failed passes in a row after which a loop is stalling processing. One failure is retried on the next pass and
    /// may be a blip; three in a row is a pattern that repeats every PollInterval.
    /// </summary>
    public const int StalledAfterFailedPasses = 3;

    private int _failedPasses;

    /// <summary>What the loop does, as the health check's description names it, such as "claims".</summary>
    public string Activity => activity;

    public int FailedPasses => Volatile.Read(ref _failedPasses);

    public bool IsStalled => FailedPasses >= StalledAfterFailedPasses;

    public void PassSucceeded() => Volatile.Write(ref _failedPasses, 0);

    public void PassFailed() => Interlocked.Increment(ref _failedPasses);
}
