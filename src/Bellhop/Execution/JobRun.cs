using Bellhop.Jobs;
using Bellhop.Storage;

namespace Bellhop.Execution;

/// <summary>
/// One claimed job as the claim loop runs it: its claim, its timeout, and who decides how the run ends. The run itself
/// does once its handler has ended, unless the node's shutdown check took the run first to hand its job back; exactly
/// one of the two writes the run's outcome.
/// </summary>
internal sealed class JobRun(ClaimedJob claimed, RunTimeout timeout)
{
    private const int HandlerRunning = 0;
    private const int HandlerEnded = 1;
    private const int HandlerCancelledForShutdown = 2;

    private int _handler;
    private int _settled;

    public ClaimedJob Claimed => claimed;

    public JobInfo Job => claimed.Job;

    public RunTimeout Timeout => timeout;

    /// <summary>Whether the handler has ended, or was never called because the shutdown came first.</summary>
    public bool HandlerHasEnded => Volatile.Read(ref _handler) != HandlerRunning;

    /// <summary>
    /// Records that the handler ended with an outcome the run writes itself, and takes the run for that write.
    /// </summary>
    /// <returns>True when the run writes its outcome; false when the shutdown check took the run first.</returns>
    public bool TryEnd()
    {
        Volatile.Write(ref _handler, HandlerEnded);
        return TrySettle();
    }

    /// <summary>
    /// Records that the handler ended by throwing OperationCanceledException after the shutdown signalled its token, or
    /// was never called because the signal came first. The shutdown check hands such a job back, as one still running.
    /// </summary>
    public void EndCancelledForShutdown() => Volatile.Write(ref _handler, HandlerCancelledForShutdown);

    /// <summary>
    /// Takes the run for the shutdown check, which hands its job back: only when its handler is still running or ended
    /// cancelled for the shutdown, and the run has not taken itself to write its outcome.
    /// </summary>
    public bool TryTakeForShutdown() => Volatile.Read(ref _handler) != HandlerEnded && TrySettle();

    private bool TrySettle() => Interlocked.Exchange(ref _settled, 1) == 0;
}
