using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;

namespace Bellhop.Tests;

/// <summary>A job whose handler waits until the test releases its number, and throws when asked.</summary>
public sealed record WaitJob(int Number, bool Throw = false) : IJob;

/// <summary>A job whose handler throws at once.</summary>
public sealed record FailingJob : IJob;

/// <summary>A job registered under a name with an alias, so a job stored under the alias can be claimed.</summary>
[JobName("reports.build", Aliases = ["build-report"])]
public sealed record ReportJob : IJob;

public sealed class WaitJobHandler : IJobHandler<WaitJob>
{
    private readonly WaitGate _gate;

    public WaitJobHandler(WaitGate gate)
    {
        _gate = gate;
        gate.HandlerConstructed();
    }

    public async Task HandleAsync(WaitJob job, JobContext ctx, CancellationToken ct)
    {
        _gate.Enter(job.Number, ctx);
        try
        {
            await _gate.WaitAsync(job.Number);
            if (job.Throw)
            {
                throw new InvalidOperationException($"wait job {job.Number} fails");
            }
        }
        finally
        {
            _gate.Exit(job.Number);
        }
    }
}

public sealed class FailingJobHandler : IJobHandler<FailingJob>
{
    public Task HandleAsync(FailingJob job, JobContext ctx, CancellationToken ct) => throw new InvalidOperationException("the failing job fails");
}

public sealed class ReportJobHandler(WaitGate gate) : IJobHandler<ReportJob>
{
    public Task HandleAsync(ReportJob job, JobContext ctx, CancellationToken ct)
    {
        gate.Enter(-1, ctx);
        gate.Exit(-1);
        return Task.CompletedTask;
    }
}

/// <summary>
/// Where wait jobs' handlers report and wait. One per host, so each node's handlers report to their own gate; tests
/// release them before the node stops.
/// </summary>
public sealed class WaitGate
{
    private readonly ConcurrentDictionary<int, TaskCompletionSource> _gates = new();
    private int _running;
    private int _maxRunning;
    private int _constructed;
    private volatile bool _releasedAll;

    /// <summary>The numbers whose handlers started, in order; a number appears once per execution.</summary>
    public ConcurrentQueue<int> Started { get; } = new();

    /// <summary>The contexts the handlers received, by job number; the latest execution's wins.</summary>
    public ConcurrentDictionary<int, JobContext> Contexts { get; } = new();

    public int Running => Volatile.Read(ref _running);

    public int MaxRunning => Volatile.Read(ref _maxRunning);

    /// <summary>How many wait-job handlers were constructed.</summary>
    public int Constructed => Volatile.Read(ref _constructed);

    public void HandlerConstructed() => Interlocked.Increment(ref _constructed);

    public void Enter(int number, JobContext context)
    {
        Contexts[number] = context;
        Started.Enqueue(number);
        var running = Interlocked.Increment(ref _running);
        int max;
        while (running > (max = Volatile.Read(ref _maxRunning)) && Interlocked.CompareExchange(ref _maxRunning, running, max) != max)
        {
        }
    }

    public void Exit(int number) => Interlocked.Decrement(ref _running);

    public Task WaitAsync(int number) => Gate(number).Task;

    public void Release(int number) => Gate(number).TrySetResult();

    /// <summary>Lets every handler, running or still to come, finish.</summary>
    public void ReleaseAll()
    {
        _releasedAll = true;
        foreach (var gate in _gates.Values)
        {
            gate.TrySetResult();
        }
    }

    private TaskCompletionSource Gate(int number)
    {
        var gate = _gates.GetOrAdd(number, _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        if (_releasedAll)
        {
            gate.TrySetResult();
        }

        return gate;
    }
}

/// <summary>A store's clock that follows a node's, at an offset the test sets, so the two never drift apart by accident.</summary>
internal sealed class FollowingClock : TimeProvider
{
    public TimeProvider? Source { get; set; }

    public TimeSpan Offset { get; set; }

    public override DateTimeOffset GetUtcNow() =>
        (Source ?? throw new InvalidOperationException("Set the clock to follow before the store reads it.")).GetUtcNow() + Offset;
}

internal static class WorkerTesting
{
    /// <summary>Registers the wait, failing and alias jobs on a node, with its own gate.</summary>
    public static BellhopBuilder AddWaitJobs(this BellhopBuilder bellhop, WaitGate gate)
    {
        bellhop.Services.AddSingleton(gate);
        return bellhop
            .AddJob<WaitJob, WaitJobHandler>()
            .AddJob<FailingJob, FailingJobHandler>()
            .AddJob<ReportJob, ReportJobHandler>();
    }

    /// <summary>Reads a job from the in-memory store behind the node, synchronously, for conditions that poll it.</summary>
    public static JobInfo Job(this IJobStore store, JobId id) =>
        store.GetJobAsync(id, CancellationToken.None).GetAwaiter().GetResult()
            ?? throw new InvalidOperationException($"The store has no job {id}.");

    public static IReadOnlyList<JobTransition> History(this IJobStore store, JobId id) =>
        store.GetJobHistoryAsync(id, CancellationToken.None).GetAwaiter().GetResult()
            ?? throw new InvalidOperationException($"The store has no job {id}.");

    /// <summary>
    /// Moves the node's clock on by <paramref name="step"/> (its PollInterval by default) until the condition holds,
    /// so the worker's polls and heartbeats keep coming.
    /// </summary>
    public static Task RunUntilAsync(this JobNode node, Func<bool> condition, string what, TimeSpan? step = null, Action? meanwhile = null) =>
        Eventually.Async(condition, what, () =>
        {
            node.Clock.Advance(step ?? node.PollInterval);
            meanwhile?.Invoke();
        });

    /// <summary>The jobs the store shows as processing under the node's lease.</summary>
    public static int ClaimsHeldBy(this IJobStore store, string node, IEnumerable<JobId> ids) =>
        ids.Count(id => store.Job(id) is { State: JobState.Processing } job && job.LeaseOwner == node);

    /// <summary>The jobs the store shows as processing under the node's lease, with that lease not yet ended at <paramref name="now"/>.</summary>
    public static int UnexpiredClaimsHeldBy(this IJobStore store, string node, IEnumerable<JobId> ids, DateTimeOffset now) =>
        ids.Count(id => store.Job(id) is { State: JobState.Processing, LeaseExpiresAt: { } end } job && job.LeaseOwner == node && end > now);
}
