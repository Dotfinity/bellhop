namespace Bellhop.Health;

/// <summary>
/// Tells whether more than a threshold of events happened within a sliding window. It keeps only the latest
/// threshold + 1 events, which is all the answer needs, so a burst of failures costs no more memory than that.
/// </summary>
/// <remarks>
/// Times are the node's monotonic timestamps, so a clock change cannot move events in or out of the window. An event
/// counts while less than the window has passed since it. Not thread-safe: <see cref="HealthSignals"/> locks around it.
/// </remarks>
internal sealed class EventWindow(TimeProvider time, int threshold, TimeSpan window)
{
    private readonly Queue<long> _events = new();

    public void Record()
    {
        _events.Enqueue(time.GetTimestamp());
        if (_events.Count > threshold + 1)
        {
            _events.Dequeue();
        }
    }

    /// <summary>Whether more than the threshold of events happened within the window up to now.</summary>
    public bool IsExceeded()
    {
        while (_events.TryPeek(out var oldest) && time.GetElapsedTime(oldest) >= window)
        {
            _events.Dequeue();
        }

        return _events.Count > threshold;
    }
}
