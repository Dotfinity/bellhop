namespace Bellhop.Nodes;

/// <summary>
/// The stop of one of the node's background loops: a token that any number of stops and the host's disposal may
/// signal, in any order and at the same time. The token is cancelled once, and stays usable after disposal.
/// </summary>
/// <remarks>
/// A host can dispose its services while a stop is still running, and some hosts stop twice: a minimal-hosting
/// application's own Run stops the host beside the one that WebApplicationFactory or a test makes. Neither may throw
/// ObjectDisposedException, nor lose the token's callbacks: a source disposed before its callbacks have run drops them,
/// so a loop waiting on the token would never end.
/// </remarks>
internal sealed class StopSignal : IDisposable
{
    private readonly CancellationTokenSource _source = new();
    private readonly Lock _gate = new();
    private Task? _signalling;
    private bool _disposed;

    public StopSignal() => Token = _source.Token;

    /// <summary>The loop's token, signalled by the first stop or by disposal.</summary>
    public CancellationToken Token { get; }

    /// <summary>Signals the token, unless a stop or disposal already has.</summary>
    /// <returns>The token's callbacks, which run on the thread pool: the first signal's, for every caller.</returns>
    public Task SignalAsync()
    {
        lock (_gate)
        {
            return SignalUnderLockAsync();
        }
    }

    /// <summary>Signals the token, and releases the source once its callbacks have run.</summary>
    public void Dispose()
    {
        Task signalling;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            signalling = SignalUnderLockAsync();
        }

        _ = signalling.ContinueWith(
            static (_, source) => ((CancellationTokenSource)source!).Dispose(),
            _source,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    // Under the lock. The source is disposed only after the first signal, so it is never cancelled once disposed.
    private Task SignalUnderLockAsync() => _signalling ??= _source.CancelAsync();
}
