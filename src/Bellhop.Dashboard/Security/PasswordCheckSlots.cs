using System.Diagnostics.CodeAnalysis;

namespace Bellhop.Dashboard.Security;

/// <summary>
/// The password checks a host's dashboards run at once, together. Each costs hundreds of milliseconds of CPU, and the
/// limits per name and per address do not stop guesses spread over many of both, or over several dashboards, from taking
/// every core, and with them the node's jobs; past this cap a check waits a little, then is refused. One per host rather
/// than one per process: a static would be state every Bellhop instance in the process shares.
/// </summary>
[SuppressMessage("Design", "CA1001", Justification = "A SemaphoreSlim holds nothing to release unless its AvailableWaitHandle is read, which this never does.")]
internal sealed class PasswordCheckSlots(int count, TimeSpan wait)
{
    /// <summary>How long a check waits for a slot before it is refused.</summary>
    public static readonly TimeSpan DefaultWait = TimeSpan.FromSeconds(2);

    private readonly SemaphoreSlim _slots = new(count, count);
    private int _inUse;
    private int _peak;

    /// <summary>The most slots ever taken at once, so tests can see the cap hold.</summary>
    internal int Peak => Volatile.Read(ref _peak);

    /// <summary>Takes a slot, waiting at most the wait on <paramref name="time"/>'s clock: false where none came free.</summary>
    public async ValueTask<bool> TryEnterAsync(TimeProvider time)
    {
        using var timeout = new CancellationTokenSource(wait, time);
        try
        {
            await _slots.WaitAsync(timeout.Token).ConfigureAwait(false);
            var inUse = Interlocked.Increment(ref _inUse);
            for (var peak = Volatile.Read(ref _peak); inUse > peak; peak = Volatile.Read(ref _peak))
            {
                Interlocked.CompareExchange(ref _peak, inUse, peak);
            }

            return true;
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            return false;
        }
    }

    /// <summary>Gives back a slot that <see cref="TryEnterAsync"/> took.</summary>
    public void Exit()
    {
        Interlocked.Decrement(ref _inUse);
        _slots.Release();
    }
}
