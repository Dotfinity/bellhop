namespace Bellhop.Execution;

/// <summary>
/// The timeout of one run of a job, counted from when it is created: once the timeout has passed, <see cref="Token"/>
/// is signalled, and a run still going <see cref="GracePeriod"/> later is abandoned. The node's shutdown can signal the
/// token instead, which ends the timeout: whichever of the two signals first decides why the run was cancelled. A
/// cancellation request signals the token too, and leaves the timeout running.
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
    private bool _timedOut;
    private bool _shutdown;

    public RunTimeout(TimeSpan timeout, TimeSpan gracePeriod, TimeProvider time)
    {
        Timeout = timeout;
        GracePeriod = gracePeriod;
        _time = time;
        _timer = time.CreateTimer(static state => ((RunTimeout)state!).Elapse(), this, timeout, System.Threading.Timeout.InfiniteTimeSpan);
    }

    public TimeSpan Timeout { get; }

    public TimeSpan GracePeriod { get; }

    /// <summary>
    /// Gets the token the run's handler is given, signalled once the timeout has passed, the node shuts down or the job's
    /// cancellation was requested.
    /// </summary>
    public CancellationToken Token => _signal.Token;

    /// <summary>Whether the timeout signalled the token, before any shutdown did.</summary>
    public bool TimedOut
    {
        get
        {
            lock (_gate)
            {
                return _timedOut;
            }
        }
    }

    /// <summary>Whether the node's shutdown signalled the token, before the timeout did.</summary>
    public bool ShutdownSignalled
    {
        get
        {
            lock (_gate)
            {
                return _shutdown;
            }
        }
    }

    /// <summary>
    /// Waits until <paramref name="execution"/> ends, or until <see cref="GracePeriod"/> has passed since the timeout
    /// signalled the token. A run signalled for the shutdown first is waited for until it ends.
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

    /// <summary>
    /// Signals the token because the node is shutting down, unless the timeout has signalled it already, and stops the
    /// timeout, so a run signalled for the shutdown never times out afterwards. A token already signalled for a
    /// cancellation request still counts as signalled for the shutdown.
    /// </summary>
    /// <returns>The token's callbacks, which run on the thread pool; completed when there was nothing to signal.</returns>
    public Task SignalShutdownAsync()
    {
        Task signalling;
        lock (_gate)
        {
            if (_disposed || _timedOut || _shutdown)
            {
                return Task.CompletedTask;
            }

            _shutdown = true;
            signalling = SignalAsync();
        }

        _timer.Dispose();
        return signalling;
    }

    /// <summary>
    /// Signals the token because the job's cancellation was requested. The timeout keeps running, so a handler that
    /// ignores the token is still abandoned <see cref="GracePeriod"/> after its timeout.
    /// </summary>
    /// <returns>The token's callbacks, which run on the thread pool; completed when there was nothing to signal.</returns>
    public Task SignalCancellationAsync()
    {
        lock (_gate)
        {
            return _disposed ? Task.CompletedTask : SignalAsync();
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
            // A timer that fires as the run is disposed, or after the shutdown signalled it, has nothing left to signal.
            if (_disposed || _shutdown)
            {
                return;
            }

            _timedOut = true;
            _ = SignalAsync();
        }

        _elapsed.TrySetResult();
    }

    /// <summary>
    /// Signals the token once, under the lock; a later signal returns the first one's callbacks rather than replacing
    /// them, so <see cref="Dispose"/> still waits for those.
    /// </summary>
    private Task SignalAsync()
    {
        if (!_signal.IsCancellationRequested)
        {
            _signalling = _signal.CancelAsync();
        }

        return _signalling;
    }
}
