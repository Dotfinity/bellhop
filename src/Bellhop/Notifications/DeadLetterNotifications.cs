using Bellhop.Jobs;

namespace Bellhop.Notifications;

/// <summary>
/// The jobs this node dead-lettered while it held the notification lease with a rule that watches dead-lettering, each
/// with the token of the lease it was queued under, waiting for the lease holder's next pass to fire those rules for them.
/// A pass fires only the jobs queued under its own lease, and discards the rest, so a job queued under a lease the node
/// lost or released is never fired, whenever it was queued. Bounded, so a flood of dead-letters cannot grow it without
/// limit: a job that finds it full is dropped and counted.
/// </summary>
/// <remarks>
/// Thread-safe: workers add jobs while the alerts duty's loop takes them. Only that loop removes entries, and new ones
/// go to the back, so the entries a peek returned stay at the front until the loop removes them.
/// </remarks>
internal sealed class DeadLetterNotifications
{
    /// <summary>The most jobs it holds.</summary>
    public const int Capacity = 1000;

    private readonly object _gate = new();
    private Queue<(string LeaseToken, JobId JobId)> _queued = new();
    private int _dropped;

    /// <summary>
    /// Queues a dead-lettered job under the token of the lease the node held, or drops and counts it when
    /// <see cref="Capacity"/> jobs are queued.
    /// </summary>
    public void Add(string leaseToken, JobId jobId)
    {
        lock (_gate)
        {
            if (_queued.Count >= Capacity)
            {
                _dropped++;
                return;
            }

            _queued.Enqueue((leaseToken, jobId));
        }
    }

    /// <summary>
    /// Discards every job queued under a lease other than <paramref name="leaseToken"/>'s, then returns the earliest
    /// queued jobs, at most <paramref name="maxCount"/> of them, which stay queued until removed.
    /// </summary>
    public IReadOnlyList<JobId> Peek(string leaseToken, int maxCount)
    {
        lock (_gate)
        {
            if (_queued.Any(e => e.LeaseToken != leaseToken))
            {
                _queued = new(_queued.Where(e => e.LeaseToken == leaseToken));
            }

            return [.. _queued.Take(maxCount).Select(e => e.JobId)];
        }
    }

    /// <summary>Removes the earliest queued job, once its firings were all written.</summary>
    public void RemoveFirst()
    {
        lock (_gate)
        {
            _queued.TryDequeue(out _);
        }
    }

    /// <summary>How many jobs were dropped since the last call, resetting the count.</summary>
    public int TakeDropped()
    {
        lock (_gate)
        {
            var dropped = _dropped;
            _dropped = 0;
            return dropped;
        }
    }
}
