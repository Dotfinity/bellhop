namespace Bellhop.Storage;

/// <summary>
/// Ends a store's waits for work: <see cref="Set"/> completes every wait in progress, and news that arrives while none
/// waits is kept for the next wait, which then completes at once.
/// </summary>
/// <remarks>
/// A store calls <see cref="WaitAsync"/> and <see cref="CancelWaits"/> under its own lock, so its disposal check and the
/// wait's registration are one step and no wait registers after its disposal. This signal takes only its own lock, always
/// after the store's.
/// </remarks>
internal sealed class WorkSignal
{
    private readonly Lock _gate = new();
    private readonly List<TaskCompletionSource> _waiters = [];
    private bool _pending;

    /// <summary>Completes when work may have arrived since the last wait completed.</summary>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled, or <see cref="CancelWaits"/> was called.</exception>
    public Task WaitAsync(CancellationToken ct)
    {
        TaskCompletionSource waiter;
        lock (_gate)
        {
            if (_pending)
            {
                _pending = false;
                return Task.CompletedTask;
            }

            waiter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _waiters.Add(waiter);
        }

        return WaitForAsync(waiter, ct);
    }

    /// <summary>Completes every wait in progress, or the next wait when none is.</summary>
    public void Set()
    {
        lock (_gate)
        {
            if (_waiters.Count == 0)
            {
                _pending = true;
                return;
            }

            foreach (var waiter in _waiters)
            {
                waiter.TrySetResult();
            }

            _waiters.Clear();
        }
    }

    /// <summary>Cancels every wait in progress, for a store that ends its waits when it is disposed.</summary>
    public void CancelWaits()
    {
        lock (_gate)
        {
            foreach (var waiter in _waiters)
            {
                waiter.TrySetCanceled();
            }

            _waiters.Clear();
        }
    }

    private async Task WaitForAsync(TaskCompletionSource waiter, CancellationToken ct)
    {
        try
        {
            await waiter.Task.WaitAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            lock (_gate)
            {
                _waiters.Remove(waiter);
            }
        }
    }
}
