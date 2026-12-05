using System.Collections.Concurrent;
using Bellhop.Events;
using Bellhop.Jobs;
using Bellhop.Storage;

namespace Bellhop.PostgreSql.Tests.Continuations;

/// <summary>A job that counts its runs under its label and throws for its first <paramref name="FailTimes"/> of them.</summary>
public sealed record ContinuationStepJob(string Label, int FailTimes = 0) : IJob;

public sealed class ContinuationStepJobHandler(ContinuationRuns runs) : IJobHandler<ContinuationStepJob>
{
    public Task HandleAsync(ContinuationStepJob job, JobContext ctx, CancellationToken ct) =>
        runs.Ran(job.Label, ctx.BatchId) <= job.FailTimes
            ? Task.FromException(new InvalidOperationException($"step {job.Label} fails"))
            : Task.CompletedTask;
}

/// <summary>How often each step job ran, by label, and the batch id its last run was given. One per test, shared by its nodes.</summary>
public sealed class ContinuationRuns
{
    private readonly ConcurrentDictionary<string, int> _runs = new();
    private readonly ConcurrentDictionary<string, string?> _batches = new();

    public int Of(string label) => _runs.GetValueOrDefault(label);

    /// <summary>The batch id the label's last run had in its context; null for none, or when it never ran.</summary>
    public string? BatchOf(string label) => _batches.GetValueOrDefault(label);

    /// <returns>How many times the label has run, this run included.</returns>
    public int Ran(string label, string? batchId = null)
    {
        _batches[label] = batchId;
        return _runs.AddOrUpdate(label, 1, (_, runs) => runs + 1);
    }
}

/// <summary>
/// The events one node raised, each with the job's state as a store of another session reads it while the observer
/// runs, so an event raised before its write committed would show the state from before.
/// </summary>
public sealed class CommittedEventLog(IJobStore reader)
{
    public ConcurrentQueue<(string Event, JobId JobId, string Node, JobState? Committed)> All { get; } = new();

    public IReadOnlyList<(string Event, string Node, JobState? Committed)> Of(JobId id) =>
        [.. All.Where(e => e.JobId == id).Select(e => (e.Event, e.Node, e.Committed))];

    public async Task RecordAsync(string name, JobEvent jobEvent)
    {
        var committed = await reader.GetJobAsync(jobEvent.JobId, CancellationToken.None);
        All.Enqueue((name, jobEvent.JobId, jobEvent.Node, committed?.State));
    }
}

public sealed class CommittedEventRecorder(CommittedEventLog log) : IJobEvents
{
    public Task OnEnqueued(JobEvent jobEvent, CancellationToken ct) => log.RecordAsync(nameof(OnEnqueued), jobEvent);

    public Task OnSucceeded(JobEvent jobEvent, CancellationToken ct) => log.RecordAsync(nameof(OnSucceeded), jobEvent);

    public Task OnDeadLettered(JobEvent jobEvent, CancellationToken ct) => log.RecordAsync(nameof(OnDeadLettered), jobEvent);

    public Task OnCancelled(JobEvent jobEvent, CancellationToken ct) => log.RecordAsync(nameof(OnCancelled), jobEvent);
}
