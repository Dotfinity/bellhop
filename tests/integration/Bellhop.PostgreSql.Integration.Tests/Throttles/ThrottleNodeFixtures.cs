using Bellhop.Jobs;

namespace Bellhop.PostgreSql.Tests.Throttles;

/// <summary>A job whose handler runs until the test lets it end.</summary>
public sealed record HeldKeyJob(int Number) : IJob;

/// <summary>
/// A job whose handler, in each attempt, succeeds, throws, or runs until it is stopped, chosen by its seed and attempt,
/// once <see cref="KeyedRuns.KeyAtMax"/> lets it.
/// </summary>
public sealed record ChaoticKeyJob(int Seed) : IJob;

public sealed class HeldKeyJobHandler(KeyedRuns runs) : IJobHandler<HeldKeyJob>
{
    public async Task HandleAsync(HeldKeyJob job, JobContext ctx, CancellationToken ct)
    {
        runs.Enter(ctx.JobId);
        try
        {
            await runs.Release.WaitAsync(ct);
        }
        finally
        {
            runs.Leave();
        }
    }
}

public sealed class ChaoticKeyJobHandler(KeyedRuns runs) : IJobHandler<ChaoticKeyJob>
{
    public async Task HandleAsync(ChaoticKeyJob job, JobContext ctx, CancellationToken ct)
    {
        runs.Enter(ctx.JobId);
        try
        {
            await runs.KeyAtMax.WaitAsync(ct);
            var random = new Random((job.Seed * 31) + ctx.Attempt);
            await Task.Delay(random.Next(0, 4), ct);
            switch (random.Next(100))
            {
                case < 50:
                    return;
                case < 75:
                    throw new InvalidOperationException("the run fails");
                default:
                    // Runs until its timeout, a lost lease or the node's stop ends it.
                    await Task.Delay(Timeout.Infinite, ct);
                    return;
            }
        }
        finally
        {
            runs.Leave();
        }
    }
}

/// <summary>The handlers of one test running now and at most at once, and the jobs they ran. One per test, shared by its nodes.</summary>
public sealed class KeyedRuns
{
    private readonly TaskCompletionSource _keyAtMax = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _running;
    private int _most;

    /// <summary>Lets one held handler end per release.</summary>
    public SemaphoreSlim Release { get; } = new(0);

    public System.Collections.Concurrent.ConcurrentQueue<JobId> Started { get; } = new();

    /// <summary>Completes once the test has seen the key at its Max: until then, every run of a ChaoticKeyJob holds its slot.</summary>
    public Task KeyAtMax => _keyAtMax.Task;

    public int Running => Volatile.Read(ref _running);

    public int MostAtOnce => Volatile.Read(ref _most);

    public void Enter(JobId job)
    {
        Started.Enqueue(job);
        var running = Interlocked.Increment(ref _running);
        int most;
        while (running > (most = Volatile.Read(ref _most)) && Interlocked.CompareExchange(ref _most, running, most) != most)
        {
        }
    }

    public void Leave() => Interlocked.Decrement(ref _running);

    public void LetRunsGoOn() => _keyAtMax.TrySetResult();
}
