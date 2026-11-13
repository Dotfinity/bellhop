namespace Bellhop.Execution;

/// <summary>
/// The timeout of one run of a job, counted from when it is created: once the timeout has passed, <see cref="Token"/>
/// is signalled, and a run still going <see cref="GracePeriod"/> later is abandoned.
/// </summary>
internal sealed class RunTimeout : IDisposable
{
    private readonly TimeProvider _time;
    private readonly CancellationTokenSource _signal = new();
    private readonly TaskCompletionSource _elapsed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly ITimer _timer;
    private readonly Lock _gate = new();
    private Task _signalling = Task.CompletedTask;
    private Task? _abandoned;
    private bool _disposed;

    public RunTimeout(TimeSpan timeout, TimeSpan gracePeriod, TimeProvider time)
    {
        Timeout = timeout;
        GracePeriod = gracePeriod;
        _time = time;
        _timer = time.CreateTimer(static state => ((RunTimeout)state!).Elapse(), this, timeout, System.Threading.Timeout.InfiniteTimeSpan);
    }

    public TimeSpan Timeout { get; }

    public TimeSpan GracePeriod { get; }

    /// <summary>Gets the token the run's handler is given, signalled once the timeout has passed.</summary>
    public CancellationToken Token => _signal.Token;

    public bool IsSignalled => _signal.IsCancellationRequested;

    /// <summary>
    /// Waits until <paramref name="execution"/> ends, or until <see cref="GracePeriod"/> has passed since the signal.
    /// </summary>
    /// <param name="execution">The run.</param>
    /// <param name="signalled">Called once when the timeout signals the token while the run is still going.</param>
    /// <returns>True when the run ended; false when it was still going after the grace period, so it is abandoned.</returns>
    public async Task<bool> WaitAsync(Task execution, Action signalled)
    {
        // Not a registration on the handler's token, so the handler's own callbacks on it cannot hold up the grace period.
        await Task.WhenAny(execution, _elapsed.Task).ConfigureAwait(false);
        if (execution.IsCompleted)
        {
            return true;
        }

        signalled();
        try
        {
            await execution.WaitAsync(GracePeriod, _time).ConfigureAwait(false);
            return true;
        }
        catch (TimeoutException)
        {
            if (execution.IsCompleted)
            {
                return true;
            }

            _abandoned = execution;
            return false;
        }
    }

    public void Dispose()
    {
        _timer.Dispose();
        Task pending;
        lock (_gate)
        {
            _disposed = true;
            pending = _abandoned is null ? _signalling : Task.WhenAll(_abandoned, _signalling);
        }

        if (pending.IsCompleted)
        {
            _signal.Dispose();
            return;
        }

        // The abandoned run may still read its token, and the handler's callbacks on it may still be running, so the
        // source lives until both have ended.
        _ = pending.ContinueWith(
            static (_, source) => ((CancellationTokenSource)source!).Dispose(),
            _signal,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    /// <summary>
    /// Signals the token with its callbacks run on the thread pool, not on the timer's thread, then lets
    /// <see cref="WaitAsync"/> go on to the grace period.
    /// </summary>
    private void Elapse()
    {
        lock (_gate)
        {
            // A timer that fires as the run is disposed has no run left to signal.
            if (_disposed)
            {
                return;
            }

            _signalling = _signal.CancelAsync();
        }

        _elapsed.TrySetResult();
    }
}
