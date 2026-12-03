namespace Bellhop.Execution;

/// <summary>
/// The worker's runs as its metrics samples read them: how many run now, and how long runs have held the worker's slots
/// since it was created, summed over the slots, so a sample can average the slots' use over its interval.
/// </summary>
internal sealed class SlotUsage(TimeProvider time)
{
    private readonly Lock _gate = new();
    private long _changedAt = time.GetTimestamp();
    private int _running;
    private TimeSpan _held;

    public void Started()
    {
        lock (_gate)
        {
            Accrue();
            _running++;
        }
    }

    public void Ended()
    {
        lock (_gate)
        {
            Accrue();
            _running--;
        }
    }

    /// <summary>The runs under way, and the slot time all runs have held so far, both at one moment.</summary>
    public (int Running, TimeSpan Held) Read()
    {
        lock (_gate)
        {
            Accrue();
            return (_running, _held);
        }
    }

    private void Accrue()
    {
        var now = time.GetTimestamp();
        _held += time.GetElapsedTime(_changedAt, now) * _running;
        _changedAt = now;
    }
}
