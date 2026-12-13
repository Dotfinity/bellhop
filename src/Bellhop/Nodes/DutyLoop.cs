namespace Bellhop.Nodes;

/// <summary>
/// The loop of one of the node's background duties, with its <see cref="StopSignal"/>: started, then stopped any number
/// of times at once and disposed by the host in any order, and started again with a new loop once a stop has ended it.
/// </summary>
/// <remarks>
/// Only the first stop to see the loop end clears it, so only that stop runs what follows a stop, such as a release, and a
/// later start runs a new loop.
/// </remarks>
internal sealed class DutyLoop : IDisposable
{
    private StopSignal? _stopping;
    private Task? _loop;

    /// <summary>Whether the loop is running, or not started yet: false once it has ended or faulted.</summary>
    public bool IsAlive => Volatile.Read(ref _loop) is not { IsCompleted: true };

    /// <summary>Starts the loop on the thread pool, unless it is running already.</summary>
    /// <param name="run">The loop, given the token that a stop or the host's disposal signals.</param>
    /// <returns>Whether this call started it.</returns>
    public bool Start(Func<CancellationToken, Task> run)
    {
        if (_loop is not null)
        {
            return false;
        }

        var stopping = _stopping = new StopSignal();
        _loop = Task.Run(() => run(stopping.Token), CancellationToken.None);
        return true;
    }

    /// <summary>
    /// Signals the loop and waits for it to end. A second stop, made while the first is still waiting, waits for the same
    /// loop.
    /// </summary>
    /// <param name="ct">Ends the wait, not the loop.</param>
    /// <param name="alongside">Started once the loop is signalled, and awaited with it.</param>
    /// <param name="beforeRelease">Awaited once the loop has ended, before the loop is cleared.</param>
    /// <returns>Whether this stop cleared the loop: false when it was not running, or another stop cleared it.</returns>
    public async Task<bool> StopAsync(
        CancellationToken ct,
        Func<CancellationToken, Task>? alongside = null,
        Func<CancellationToken, Task>? beforeRelease = null)
    {
        if (Volatile.Read(ref _loop) is not { } loop || Volatile.Read(ref _stopping) is not { } stopping)
        {
            return false;
        }

        await stopping.SignalAsync().ConfigureAwait(false);
        var ended = loop.WaitAsync(ct);
        await (alongside is null ? ended : Task.WhenAll(ended, alongside(ct))).ConfigureAwait(false);
        if (beforeRelease is not null)
        {
            await beforeRelease(ct).ConfigureAwait(false);
        }

        if (Interlocked.CompareExchange(ref _loop, null, loop) != loop)
        {
            return false;
        }

        Interlocked.CompareExchange(ref _stopping, null, stopping);
        stopping.Dispose();
        return true;
    }

    /// <summary>Ends a loop the host disposes without stopping it first, or while a stop is still running.</summary>
    public void Dispose() => Volatile.Read(ref _stopping)?.Dispose();
}
