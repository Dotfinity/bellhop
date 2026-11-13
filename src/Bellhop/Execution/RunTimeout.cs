namespace Bellhop.Execution;

/// <summary>
/// The timeout of one run of a job, counted from when it is created: once the timeout has passed, <see cref="Token"/>
/// is signalled, and a run still going <see cref="GracePeriod"/> later is abandoned.
/// </summary>
internal sealed class RunTimeout(TimeSpan timeout, TimeSpan gracePeriod, TimeProvider time) : IDisposable
{
    private readonly CancellationTokenSource _signal = new(timeout, time);
    private Task? _abandoned;

    public TimeSpan Timeout => timeout;

    public TimeSpan GracePeriod => gracePeriod;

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
        try
        {
            await execution.WaitAsync(_signal.Token).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (_signal.IsCancellationRequested)
        {
            if (execution.IsCompleted)
            {
                return true;
            }
        }

        signalled();
        try
        {
            await execution.WaitAsync(gracePeriod, time).ConfigureAwait(false);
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
        if (_abandoned is null)
        {
            _signal.Dispose();
            return;
        }

        // The abandoned run may still read its token, so the source lives until the run ends.
        _ = _abandoned.ContinueWith(
            static (_, source) => ((CancellationTokenSource)source!).Dispose(),
            _signal,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }
}
