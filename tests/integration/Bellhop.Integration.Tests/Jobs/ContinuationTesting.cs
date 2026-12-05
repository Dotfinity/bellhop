using System.Collections.Concurrent;
using Bellhop.Events;
using Bellhop.Jobs;
using Bellhop.Storage;
using Bellhop.Tests.Events;
using Microsoft.Extensions.DependencyInjection;

namespace Bellhop.Tests.Jobs;

/// <summary>A job that records its context under its label and throws for its first <paramref name="FailTimes"/> runs.</summary>
public sealed record StepJob(string Label, int FailTimes = 0) : IJob;

public sealed class StepJobHandler(StepLog log) : IJobHandler<StepJob>
{
    public Task HandleAsync(StepJob job, JobContext ctx, CancellationToken ct)
    {
        var run = log.Ran(job.Label, ctx);
        return run <= job.FailTimes
            ? Task.FromException(new InvalidOperationException($"step {job.Label} fails at run {run}"))
            : Task.CompletedTask;
    }
}

/// <summary>What the step jobs saw, by label, in the order they ran. One per host.</summary>
public sealed class StepLog
{
    private readonly ConcurrentDictionary<string, int> _runs = new();

    public ConcurrentQueue<(string Label, JobContext Context)> Runs { get; } = new();

    public IReadOnlyList<JobContext> Of(string label) => [.. Runs.Where(r => r.Label == label).Select(r => r.Context)];

    /// <returns>How many times the label has run, this run included.</returns>
    public int Ran(string label, JobContext context)
    {
        Runs.Enqueue((label, context));
        return _runs.AddOrUpdate(label, 1, (_, runs) => runs + 1);
    }
}

/// <summary>How a <see cref="ContinuingJob"/>'s handler creates its jobs.</summary>
public enum ContinueHow
{
    /// <summary>Adds an OnSuccess continuation of the running job itself.</summary>
    OfItself,

    /// <summary>Adds an OnSuccess continuation of the job <see cref="ContinuingJob.Other"/> names.</summary>
    OfAnother,

    /// <summary>Creates a chain of two steps.</summary>
    Chain,
}

/// <summary>A job whose handler adds continuations or creates a chain, of step jobs labelled after it.</summary>
public sealed record ContinuingJob(string Label, ContinueHow How, string? Other = null) : IJob;

public sealed class ContinuingJobHandler(IJobClient client, CreatedLog log) : IJobHandler<ContinuingJob>
{
    public async Task HandleAsync(ContinuingJob job, JobContext ctx, CancellationToken ct)
    {
        switch (job.How)
        {
            case ContinueHow.OfItself:
                log.Add(job.Label, (await client.ContinueWithAsync(ctx.JobId, new StepJob($"{job.Label}-next"), ContinuationCondition.OnSuccess, ct: ct)).JobId);
                break;
            case ContinueHow.OfAnother:
                var other = new JobId(job.Other ?? throw new InvalidOperationException("No job to continue."));
                log.Add(job.Label, (await client.ContinueWithAsync(other, new StepJob($"{job.Label}-next"), ContinuationCondition.OnSuccess, ct: ct)).JobId);
                break;
            default:
                var steps = await client.ChainAsync([new ChainStep(new StepJob($"{job.Label}-1")), new ChainStep(new StepJob($"{job.Label}-2"))], ct);
                foreach (var step in steps)
                {
                    log.Add(job.Label, step.JobId);
                }

                break;
        }
    }
}

/// <summary>The jobs the continuing jobs' handlers created, by the creating job's label, in order.</summary>
public sealed class CreatedLog
{
    public ConcurrentQueue<(string Label, JobId Id)> Created { get; } = new();

    public IReadOnlyList<JobId> Of(string label) => [.. Created.Where(c => c.Label == label).Select(c => c.Id)];

    public void Add(string label, JobId id) => Created.Enqueue((label, id));
}

/// <summary>
/// Hears every job event, recording each when it is called; an event that finishes a job is recorded once more, with
/// " done" added to its name, after a short real-time pause, so a test can tell whether another event was raised
/// while it was still running.
/// </summary>
public sealed class OrderedObserver(EventLog log) : IJobEvents
{
    private static readonly TimeSpan _pause = TimeSpan.FromMilliseconds(50);

    public Task OnEnqueued(JobEvent jobEvent, CancellationToken ct) => log.Record(nameof(OnEnqueued), jobEvent, this);

    public Task OnStarted(JobEvent jobEvent, CancellationToken ct) => log.Record(nameof(OnStarted), jobEvent, this);

    public Task OnSucceeded(JobEvent jobEvent, CancellationToken ct) => FinishedAsync(nameof(OnSucceeded), jobEvent);

    public Task OnFailed(JobEvent jobEvent, CancellationToken ct) => log.Record(nameof(OnFailed), jobEvent, this);

    public Task OnDeadLettered(JobEvent jobEvent, CancellationToken ct) => FinishedAsync(nameof(OnDeadLettered), jobEvent);

    public Task OnCancelled(JobEvent jobEvent, CancellationToken ct) => FinishedAsync(nameof(OnCancelled), jobEvent);

    private async Task FinishedAsync(string name, JobEvent jobEvent)
    {
        await log.Record(name, jobEvent, this);

        // Not the event's token: one raised as the node stops still records its end.
        await Task.Delay(_pause, CancellationToken.None);
        await log.Record($"{name} done", jobEvent, this);
    }
}

internal static class ContinuationTesting
{
    /// <summary>The queue no test worker drains, so a released continuation put there stays enqueued.</summary>
    public const string Elsewhere = "elsewhere";

    public static readonly EnqueueOptions InElsewhere = new() { Queue = Elsewhere };

    /// <summary>Registers the step and continuing jobs on a node, with its own logs.</summary>
    public static BellhopBuilder AddStepJobs(this BellhopBuilder bellhop, StepLog log, CreatedLog? created = null)
    {
        bellhop.Services.AddSingleton(log);
        bellhop.Services.AddSingleton(created ?? new CreatedLog());
        return bellhop.AddJob<StepJob, StepJobHandler>().AddJob<ContinuingJob, ContinuingJobHandler>();
    }

    /// <summary>The events a job heard, by name, in order, without the " done" records.</summary>
    public static IReadOnlyList<(string Event, string Node)> EventsOf(this EventLog log, JobId id) =>
        [.. log.Of(id).Where(e => !e.Event.EndsWith(" done", StringComparison.Ordinal)).Select(e => (e.Event, e.Job.Node))];

    /// <summary>Where in the log an event of the job was recorded; -1 when it was not.</summary>
    public static int IndexOf(this EventLog log, string name, JobId id) =>
        log.All.ToList().FindIndex(e => e.Event == name && e.Job.JobId == id);

    /// <summary>
    /// Asserts each continuation heard OnCancelled once, on the node, only after the parent's own event and each
    /// continuation's parent's OnCancelled had ended.
    /// </summary>
    public static void ShouldHaveCancelledAfter(
        this EventLog log, string parentEvent, JobId parent, IReadOnlyList<(JobId Id, JobId Parent)> continuations, string node)
    {
        var parentDone = log.IndexOf($"{parentEvent} done", parent);
        parentDone.Should().BeGreaterThanOrEqualTo(0, "the parent's {0} was raised", parentEvent);
        foreach (var (id, above) in continuations)
        {
            log.Of(id).Where(e => e.Event == "OnCancelled").Should().ContainSingle()
                .Which.Job.Node.Should().Be(node, "the node that made the parent's transition raises it");
            var cancelled = log.IndexOf("OnCancelled", id);
            cancelled.Should().BeGreaterThan(
                parentDone, "{0}'s OnCancelled comes after the parent's {1} has ended; the events were {2}", id, parentEvent, Order(log));
            if (above != parent)
            {
                cancelled.Should().BeGreaterThan(log.IndexOf("OnCancelled done", above), "{0} is cancelled after {1}, the job it continues", id, above);
            }
        }
    }

    private static string Order(EventLog log) => string.Join(", ", log.All.Select(e => $"{e.Event} {e.Job.JobId.Value.TrimStart('0')}"));

    /// <summary>The store's job count, read job by job, for checking a refused call stored nothing.</summary>
    public static int JobCount(this InMemoryJobStore store) => store.ListJobs().Count;
}
