using Bellhop.Jobs;

namespace Bellhop.Benchmarks.Tests.Harness;

/// <summary>Records when each recurring occurrence's job first started, by its id, and how often it ran. Thread-safe.</summary>
public sealed class CronTickRecorder(TimeProvider time)
{
    private readonly Lock _gate = new();
    private readonly Dictionary<JobId, (DateTimeOffset StartedAt, int Runs)> _starts = [];

    public void RecordStart(JobId jobId)
    {
        var startedAt = time.GetUtcNow();
        lock (_gate)
        {
            _starts[jobId] = _starts.TryGetValue(jobId, out var first) ? (first.StartedAt, first.Runs + 1) : (startedAt, 1);
        }
    }

    /// <summary>When each job that ran first started.</summary>
    public IReadOnlyDictionary<JobId, DateTimeOffset> Starts()
    {
        lock (_gate)
        {
            return _starts.ToDictionary(s => s.Key, s => s.Value.StartedAt);
        }
    }

    /// <summary>The repeat executions of the given jobs.</summary>
    public int DuplicatesAmong(IEnumerable<JobId> jobIds)
    {
        ArgumentNullException.ThrowIfNull(jobIds);
        lock (_gate)
        {
            return jobIds.Sum(id => _starts.TryGetValue(id, out var start) ? start.Runs - 1 : 0);
        }
    }
}
