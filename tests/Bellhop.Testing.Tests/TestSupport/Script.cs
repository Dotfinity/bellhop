using System.Collections.Concurrent;
using Bellhop.Jobs;

namespace Bellhop.Testing.Tests.TestSupport;

/// <summary>
/// What each <see cref="ScriptedJob"/> does, by its key, and every run, in order. A key with no step returns at once.
/// </summary>
public sealed class Script
{
    private readonly ConcurrentDictionary<int, Func<ScriptedJob, JobContext, IJobClient, CancellationToken, Task>> _steps = new();
    private readonly ConcurrentQueue<Run> _runs = new();

    public IReadOnlyList<Run> Runs => [.. _runs];

    public void On(int key, Func<ScriptedJob, JobContext, IJobClient, CancellationToken, Task> step) => _steps[key] = step;

    public void Throw(int key, Exception exception) => On(key, (_, _, _, _) => Task.FromException(exception));

    public int RunsOf(int key) => _runs.Count(run => run.Key == key);

    public Task RunAsync(ScriptedJob job, JobContext ctx, IJobClient client, DateTimeOffset now, CancellationToken ct)
    {
        _runs.Enqueue(new Run(job.Key, ctx.JobId, ctx.Attempt, ctx.ScheduledAt, now, Environment.CurrentManagedThreadId));
        return _steps.TryGetValue(job.Key, out var step) ? step(job, ctx, client, ct) : Task.CompletedTask;
    }

    /// <summary>One run of a scripted job, with the time on the node's clock and the thread its handler started on.</summary>
    public sealed record Run(int Key, JobId JobId, int Attempt, DateTimeOffset? ScheduledAt, DateTimeOffset RanAt, int ThreadId);
}
