using Bellhop.Jobs;
using Bellhop.Storage;

namespace Bellhop.Execution;

/// <summary>
/// One claimed job as the claim loop runs it: its claim, its timeout, and who decides how the run ends. The run itself
/// does once its handler has ended, unless the node's shutdown check took the run first to hand its job back or cancel
/// it; exactly one of the two writes the run's outcome.
/// </summary>
internal sealed class JobRun(ClaimedJob claimed, RunTimeout timeout)
{
    private const int _handlerRunning = 0;
    private const int _handlerEnded = 1;
    private const int _handlerCancelledForShutdown = 2;

    private int _handler;
    private int _settled;
    private int _cancellationRequested;
    private int _detached;
    private int _slotGivenBack;
    private Task? _execution;

    public ClaimedJob Claimed => claimed;

    public JobInfo Job => claimed.Job;

    public RunTimeout Timeout => timeout;

    /// <summary>Whether the handler has ended, or was never called because the shutdown came first.</summary>
    public bool HandlerHasEnded => Volatile.Read(ref _handler) != _handlerRunning;

    /// <summary>
    /// Whether the handler's code is executing now: it was called and has neither returned nor thrown, also when the run
    /// has abandoned it.
    /// </summary>
    public bool HandlerIsExecuting => Volatile.Read(ref _execution) is { IsCompleted: false };

    /// <summary>Whether the handler was called; false when the shutdown came before it.</summary>
    public bool HandlerWasCalled => Volatile.Read(ref _execution) is not null;

    /// <summary>Whether this node learned that the job's cancellation was requested, and signalled the handler's token.</summary>
    public bool CancellationRequested => Volatile.Read(ref _cancellationRequested) == 1;

    /// <summary>Records the execution of the handler, so <see cref="HandlerIsExecuting"/> can tell when it ends.</summary>
    public void Started(Task execution) => Volatile.Write(ref _execution, execution);

    /// <summary>Records that the job's cancellation was requested.</summary>
    /// <returns>True the first time; false when it was already recorded.</returns>
    public bool RequestCancellation() => Interlocked.Exchange(ref _cancellationRequested, 1) == 0;

    /// <summary>
    /// Takes the run's one record that its handler runs on without its claim, while the handler is still executing, so
    /// an abandoned handler that also lost its lease is warned about and recorded once.
    /// </summary>
    /// <returns>True the first time while the handler executes; false when it has ended or was already recorded.</returns>
    public bool TryDetach() => HandlerIsExecuting && Interlocked.Exchange(ref _detached, 1) == 0;

    /// <summary>Takes the run's slot back for the claim loop, once: when its handler lost its lease, or when the run ends.</summary>
    /// <returns>True the first time; false when the slot was already given back.</returns>
    public bool TryGiveSlotBack() => Interlocked.Exchange(ref _slotGivenBack, 1) == 0;

    /// <summary>
    /// Records that the handler ended with an outcome the run writes itself, and takes the run for that write.
    /// </summary>
    /// <returns>True when the run writes its outcome; false when the shutdown check took the run first.</returns>
    public bool TryEnd()
    {
        Volatile.Write(ref _handler, _handlerEnded);
        return TrySettle();
    }

    /// <summary>
    /// Records that the handler ended by throwing OperationCanceledException after the shutdown signalled its token, or
    /// was never called because the signal came first. The shutdown check hands such a job back, as one still running,
    /// or cancels it when its cancellation was requested.
    /// </summary>
    public void EndCancelledForShutdown() => Volatile.Write(ref _handler, _handlerCancelledForShutdown);

    /// <summary>
    /// Takes the run for the shutdown check, which hands its job back or cancels it: only when its handler is still
    /// running or ended cancelled for the shutdown, and the run has not taken itself to write its outcome.
    /// </summary>
    public bool TryTakeForShutdown() => Volatile.Read(ref _handler) != _handlerEnded && TrySettle();

    private bool TrySettle() => Interlocked.Exchange(ref _settled, 1) == 0;
}
