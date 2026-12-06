namespace Bellhop.Benchmarks.Tests.Harness;

/// <summary>
/// Records each bench job's executions by sequence number, as its handler reports them, so a measure counts the jobs
/// that ran rather than those stored. Thread-safe: handlers run on many threads at once.
/// </summary>
public sealed class ExecutionRecorder(TimeProvider time)
{
    private static readonly TimeSpan _pollStep = TimeSpan.FromMilliseconds(20);

    private readonly Lock _gate = new();
    private readonly Dictionary<long, Execution> _executions = [];
    private readonly Dictionary<long, TaskCompletionSource<Execution>> _startWaiters = [];

    public void RecordStart(long sequence)
    {
        var started = new Execution(sequence, time.GetUtcNow(), time.GetTimestamp(), EndTimestamp: null, Runs: 1);
        TaskCompletionSource<Execution>? waiter;
        lock (_gate)
        {
            if (_executions.TryGetValue(sequence, out var first))
            {
                _executions[sequence] = first with { Runs = first.Runs + 1 };
                return;
            }

            _executions.Add(sequence, started);
            _startWaiters.Remove(sequence, out waiter);
        }

        waiter?.TrySetResult(started);
    }

    /// <summary>Records the end of the job's first execution; a later one's end is not recorded.</summary>
    public void RecordEnd(long sequence)
    {
        var ended = time.GetTimestamp();
        lock (_gate)
        {
            if (_executions.TryGetValue(sequence, out var execution) && execution.EndTimestamp is null)
            {
                _executions[sequence] = execution with { EndTimestamp = ended };
            }
        }
    }

    /// <summary>Waits for the job's handler to start; false when it did not start within <paramref name="timeout"/>.</summary>
    public async Task<bool> WaitForStartAsync(long sequence, TimeSpan timeout, CancellationToken ct)
    {
        Task<Execution> started;
        lock (_gate)
        {
            if (_executions.ContainsKey(sequence))
            {
                return true;
            }

            if (!_startWaiters.TryGetValue(sequence, out var waiter))
            {
                waiter = new TaskCompletionSource<Execution>(TaskCreationOptions.RunContinuationsAsynchronously);
                _startWaiters.Add(sequence, waiter);
            }

            started = waiter.Task;
        }

        try
        {
            await started.WaitAsync(timeout, time, ct);
            return true;
        }
        catch (TimeoutException)
        {
            return false;
        }
    }

    /// <summary>
    /// Waits until every job of the sequences <paramref name="first"/> to first + count - 1 has run; false when some had
    /// not within <paramref name="timeout"/>.
    /// </summary>
    public async Task<bool> WaitForExecutedAsync(long first, int count, TimeSpan timeout, CancellationToken ct)
    {
        var waitStarted = time.GetTimestamp();
        while (RecordedCount() < count || Tally(first, count).Executed < count)
        {
            if (time.GetElapsedTime(waitStarted) >= timeout)
            {
                return false;
            }

            await Task.Delay(_pollStep, time, ct);
        }

        return true;
    }

    // Checked before a full tally, so a wait for tens of thousands of jobs does not hold the handlers' lock for a scan
    // of all of them on every poll while they run.
    private int RecordedCount()
    {
        lock (_gate)
        {
            return _executions.Count;
        }
    }

    /// <summary>The sequences <paramref name="first"/> to first + count - 1 counted as enqueued, executed and duplicated.</summary>
    public JobTally Tally(long first, int count)
    {
        int executed = 0, duplicates = 0;
        lock (_gate)
        {
            for (var sequence = first; sequence < first + count; sequence++)
            {
                if (_executions.TryGetValue(sequence, out var execution))
                {
                    executed++;
                    duplicates += execution.Runs - 1;
                }
            }
        }

        return new JobTally(count, executed, duplicates);
    }

    /// <summary>The executions of the sequences <paramref name="first"/> to first + count - 1 that ran, by sequence.</summary>
    public IReadOnlyDictionary<long, Execution> Executions(long first, int count)
    {
        var executions = new Dictionary<long, Execution>();
        lock (_gate)
        {
            for (var sequence = first; sequence < first + count; sequence++)
            {
                if (_executions.TryGetValue(sequence, out var execution))
                {
                    executions.Add(sequence, execution);
                }
            }
        }

        return executions;
    }
}
