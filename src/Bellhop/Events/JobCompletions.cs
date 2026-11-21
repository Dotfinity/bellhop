using Bellhop.Jobs;

namespace Bellhop.Events;

/// <summary>
/// Tells the completion waits of this node that a job finished here: succeeded, was dead-lettered or was cancelled. A
/// job that finishes on another node is not signalled; the waits read the store for that.
/// </summary>
/// <remarks>Safe to use from several threads: watches are added, signalled and removed under one lock.</remarks>
internal sealed class JobCompletions
{
    private readonly object _gate = new();
    private readonly Dictionary<JobId, List<Watch>> _watches = [];

    /// <summary>How many jobs are watched now; none once every wait has returned.</summary>
    public int WatchedJobs
    {
        get
        {
            lock (_gate)
            {
                return _watches.Count;
            }
        }
    }

    /// <summary>Starts watching a job; dispose the watch to stop.</summary>
    public Watch Start(JobId jobId)
    {
        var watch = new Watch(this, jobId);
        lock (_gate)
        {
            if (!_watches.TryGetValue(jobId, out var watching))
            {
                _watches[jobId] = watching = [];
            }

            watching.Add(watch);
        }

        return watch;
    }

    /// <summary>Wakes every watch of the job.</summary>
    public void Signal(JobId jobId)
    {
        Watch[] watching;
        lock (_gate)
        {
            if (!_watches.TryGetValue(jobId, out var watches))
            {
                return;
            }

            watching = [.. watches];
        }

        foreach (var watch in watching)
        {
            watch.Wake();
        }
    }

    private void Stop(Watch watch)
    {
        lock (_gate)
        {
            if (_watches.TryGetValue(watch.JobId, out var watching) && watching.Remove(watch) && watching.Count == 0)
            {
                _watches.Remove(watch.JobId);
            }
        }
    }

    /// <summary>One wait's watch of a job.</summary>
    internal sealed class Watch(JobCompletions owner, JobId jobId) : IDisposable
    {
        private TaskCompletionSource _signal = NewSignal();

        public JobId JobId { get; } = jobId;

        /// <summary>Completes at the first signal since the last <see cref="Rearm"/>; at once when one came already.</summary>
        public Task Signalled => Volatile.Read(ref _signal).Task;

        /// <summary>
        /// Forgets a signal already taken. Call it before each read of the job: a signal after it wakes the next wait,
        /// and one before it is seen by the read itself, since a job is signalled only once its outcome is stored.
        /// </summary>
        public void Rearm()
        {
            var current = Volatile.Read(ref _signal);
            if (current.Task.IsCompleted)
            {
                Interlocked.CompareExchange(ref _signal, NewSignal(), current);
            }
        }

        public void Dispose() => owner.Stop(this);

        internal void Wake() => Volatile.Read(ref _signal).TrySetResult();

        // The waiter resumes on its own, never inside the transition that signalled it.
        private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
