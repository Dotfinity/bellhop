using Bellhop.Jobs;

namespace Bellhop.Notifications;

/// <summary>
/// The jobs this node dead-lettered while it held the notification lease with a rule that watches dead-lettering, waiting
/// for the lease holder's next pass to fire those rules for them. Bounded, so a flood of dead-letters cannot grow it
/// without limit: an id that finds it full is dropped and counted.
/// </summary>
/// <remarks>Thread-safe: workers add ids while the alerts duty's loop takes them.</remarks>
internal sealed class DeadLetterNotifications
{
    /// <summary>The most ids it holds.</summary>
    public const int Capacity = 1000;

    private readonly object _gate = new();
    private readonly Queue<JobId> _queued = new();
    private int _dropped;

    /// <summary>Queues a dead-lettered job's id, or drops and counts it when <see cref="Capacity"/> ids are queued.</summary>
    public void Add(JobId jobId)
    {
        lock (_gate)
        {
            if (_queued.Count >= Capacity)
            {
                _dropped++;
                return;
            }

            _queued.Enqueue(jobId);
        }
    }

    /// <summary>The earliest queued ids, at most <paramref name="maxCount"/> of them, which stay queued until removed.</summary>
    public IReadOnlyList<JobId> Peek(int maxCount)
    {
        lock (_gate)
        {
            return [.. _queued.Take(maxCount)];
        }
    }

    /// <summary>Removes the earliest <paramref name="count"/> ids, once they were handled.</summary>
    public void Remove(int count)
    {
        lock (_gate)
        {
            for (var i = 0; i < count && _queued.Count > 0; i++)
            {
                _queued.Dequeue();
            }
        }
    }

    /// <summary>How many ids were dropped since the last call, resetting the count.</summary>
    public int TakeDropped()
    {
        lock (_gate)
        {
            var dropped = _dropped;
            _dropped = 0;
            return dropped;
        }
    }

    /// <summary>Removes every queued id, once another node may hold the lease.</summary>
    public void Clear()
    {
        lock (_gate)
        {
            _queued.Clear();
        }
    }
}
