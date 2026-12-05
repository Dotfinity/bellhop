using System.Collections.Concurrent;
using System.Text.Json;
using Bellhop.Attributes;
using Bellhop.Jobs;
using Bellhop.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace Bellhop.Tests.Execution;

/// <summary>What a timeout job's handler does with its token.</summary>
public enum TimeoutBehaviour
{
    /// <summary>Returns at once.</summary>
    Returns,

    /// <summary>Awaits the test's release without looking at its token, then returns or throws as released.</summary>
    IgnoresToken,

    /// <summary>Blocks its thread until the test's release without looking at its token, then returns or throws as released.</summary>
    BlocksIgnoringToken,

    /// <summary>Throws OperationCanceledException once its token is signalled.</summary>
    ThrowsWhenSignalled,

    /// <summary>Returns normally once its token is signalled.</summary>
    ReturnsWhenSignalled,

    /// <summary>Throws an InvalidOperationException once its token is signalled.</summary>
    ThrowsOtherWhenSignalled,

    /// <summary>Throws a PermanentJobFailureException once its token is signalled.</summary>
    ThrowsPermanentWhenSignalled,

    /// <summary>
    /// Registers a callback on its token that blocks until the test's release, then awaits the release without looking
    /// at its token.
    /// </summary>
    BlocksInItsTokenCallback,

    /// <summary>
    /// Awaits the test's release without looking at its token, then throws OperationCanceledException if its token was
    /// signalled by then, and returns otherwise.
    /// </summary>
    HonoursItsTokenOnRelease,

    /// <summary>
    /// Returns once its token is signalled, while a callback it registered on the token blocks until the test's
    /// release, so whoever signalled the token waits until the test has seen how the handler ended.
    /// </summary>
    ReturnsBeforeItsTokenCallbackEnds,

    /// <summary>
    /// Throws OperationCanceledException once its token is signalled, while a callback it registered on the token blocks
    /// until the test's release.
    /// </summary>
    ThrowsBeforeItsTokenCallbackEnds,

    /// <summary>
    /// Throws an InvalidOperationException once its token is signalled, while a callback it registered on the token
    /// blocks until the test's release.
    /// </summary>
    ThrowsOtherBeforeItsTokenCallbackEnds,
}

/// <summary>A job whose handler does with its token what it says, at every attempt.</summary>
public sealed record TimeoutJob(int Number, TimeoutBehaviour Behaviour) : IJob;

/// <summary>A job type whose attribute sets a 90-second timeout.</summary>
[Timeout(90)]
public sealed record AttributedTimeoutJob(int Number) : IJob;

/// <summary>A job type whose attribute sets the longest timeout allowed, 30 days.</summary>
[Timeout(2_592_000)]
public sealed record LongestTimeoutJob : IJob;

/// <summary>A job type whose attribute sets one second more than 30 days.</summary>
[Timeout(2_592_001)]
public sealed record TooLongTimeoutJob : IJob;

[Timeout(0)]
public sealed record ZeroTimeoutJob : IJob;

public sealed class TimeoutJobHandler(TimeoutLog log) : IJobHandler<TimeoutJob>
{
    public async Task HandleAsync(TimeoutJob job, JobContext ctx, CancellationToken ct)
    {
        var run = log.Enter(job.Number, ctx.Attempt, ct);
        try
        {
            switch (job.Behaviour)
            {
                case TimeoutBehaviour.Returns:
                    return;
                case TimeoutBehaviour.IgnoresToken:
                    if (await run.Released)
                    {
                        throw new InvalidOperationException($"timeout job {job.Number} fails late at attempt {ctx.Attempt}");
                    }

                    return;
                case TimeoutBehaviour.BlocksIgnoringToken:
                    // A real wait as a backstop, so a test that forgets to release cannot hang the run for ever.
                    if (run.Released.Wait(TimeSpan.FromSeconds(30), CancellationToken.None) && run.Released.Result)
                    {
                        throw new InvalidOperationException($"timeout job {job.Number} fails late at attempt {ctx.Attempt}");
                    }

                    return;
                case TimeoutBehaviour.ThrowsWhenSignalled:
                    await run.Signalled;
                    ct.ThrowIfCancellationRequested();
                    return;
                case TimeoutBehaviour.ReturnsWhenSignalled:
                    await run.Signalled;
                    return;
                case TimeoutBehaviour.ThrowsOtherWhenSignalled:
                    await run.Signalled;
                    throw new InvalidOperationException($"timeout job {job.Number} fails after its signal at attempt {ctx.Attempt}");
                case TimeoutBehaviour.ThrowsPermanentWhenSignalled:
                    await run.Signalled;
                    throw new PermanentJobFailureException($"timeout job {job.Number} fails for good after its signal at attempt {ctx.Attempt}");
                case TimeoutBehaviour.BlocksInItsTokenCallback:
                    // A real wait as a backstop, so a test that forgets to release cannot block the callback for ever.
                    using (ct.Register(() => run.Released.Wait(TimeSpan.FromSeconds(30), CancellationToken.None)))
                    {
                        await run.Released;
                    }

                    return;
                case TimeoutBehaviour.HonoursItsTokenOnRelease:
                    await run.Released;
                    ct.ThrowIfCancellationRequested();
                    return;
                case TimeoutBehaviour.ReturnsBeforeItsTokenCallbackEnds:
                    await run.HoldingTheSignal(ct);
                    return;
                case TimeoutBehaviour.ThrowsBeforeItsTokenCallbackEnds:
                    await run.HoldingTheSignal(ct);
                    ct.ThrowIfCancellationRequested();
                    return;
                case TimeoutBehaviour.ThrowsOtherBeforeItsTokenCallbackEnds:
                    await run.HoldingTheSignal(ct);
                    throw new InvalidOperationException($"timeout job {job.Number} fails after its signal at attempt {ctx.Attempt}");
                default:
                    throw new ArgumentOutOfRangeException(nameof(job));
            }
        }
        finally
        {
            run.End();
        }
    }
}

public sealed class AttributedTimeoutJobHandler(TimeoutLog log) : IJobHandler<AttributedTimeoutJob>
{
    public async Task HandleAsync(AttributedTimeoutJob job, JobContext ctx, CancellationToken ct)
    {
        var run = log.Enter(job.Number, ctx.Attempt, ct);
        try
        {
            await run.Signalled;
        }
        finally
        {
            run.End();
        }
    }
}

/// <summary>One execution of a timeout job's handler: the token it was given, and the test's release.</summary>
public sealed class TimeoutRun
{
    private readonly TaskCompletionSource<bool> _released = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _signalled = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private volatile bool _holding;

    public TimeoutRun(CancellationToken token)
    {
        Token = token;
        token.Register(() => _signalled.TrySetResult());
    }

    public CancellationToken Token { get; }

    /// <summary>Completes with true when the test releases the handler to throw, false to return.</summary>
    public Task<bool> Released => _released.Task;

    public Task Signalled => _signalled.Task;

    public bool HasEnded => _ended.Task.IsCompleted;

    /// <summary>
    /// Whether the handler has registered the callback of <see cref="HoldingTheSignal"/>. A test signals the token only
    /// after that: a callback registered on a token already signalled runs at once on the handler's own thread, and
    /// would block the handler instead of the code that signalled it.
    /// </summary>
    public bool IsHoldingTheSignal => _holding;

    public void Release(bool fail = false) => _released.TrySetResult(fail);

    /// <summary>
    /// Completes once the token is signalled, from a callback that then blocks until the test's release, so the code
    /// that signalled the token, waiting for its callbacks, waits for the test too. The registration is never disposed:
    /// disposing it would wait for that callback.
    /// </summary>
    public Task HoldingTheSignal(CancellationToken token)
    {
        var reacted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = token.Register(() =>
        {
            reacted.TrySetResult();

            // A real wait as a backstop, so a test that forgets to release cannot block the callback for ever.
            _released.Task.Wait(TimeSpan.FromSeconds(30), CancellationToken.None);
        });
        _holding = true;
        return reacted.Task;
    }

    public void End() => _ended.TrySetResult();
}

/// <summary>The runs of the timeout jobs' handlers, by job number and attempt. One per host.</summary>
public sealed class TimeoutLog
{
    private readonly ConcurrentDictionary<(int Number, int Attempt), TimeoutRun> _runs = new();

    public int Started => _runs.Count;

    public bool HasStarted(int number, int attempt = 1) => _runs.ContainsKey((number, attempt));

    public TimeoutRun Run(int number, int attempt = 1) =>
        _runs.TryGetValue((number, attempt), out var run) ? run : throw new InvalidOperationException($"Timeout job {number} has not run attempt {attempt}.");

    public TimeoutRun Enter(int number, int attempt, CancellationToken token) => _runs.GetOrAdd((number, attempt), _ => new TimeoutRun(token));

    /// <summary>Lets every handler that waits for the test return.</summary>
    public void ReleaseAll()
    {
        foreach (var run in _runs.Values)
        {
            run.Release();
        }
    }
}

internal static class TimeoutTesting
{
    /// <summary>Registers the timeout jobs on a node, with its own log.</summary>
    public static BellhopBuilder AddTimeoutJobs(this BellhopBuilder bellhop, TimeoutLog log)
    {
        bellhop.Services.AddSingleton(log);
        return bellhop.AddJob<TimeoutJob, TimeoutJobHandler>().AddJob<AttributedTimeoutJob, AttributedTimeoutJobHandler>();
    }

    /// <summary>A timeout job stored as if enqueued, before any node starts, so a worker claims it as it starts.</summary>
    public static JobId InsertTimeoutJob(
        this InMemoryJobStore store,
        int number,
        TimeoutBehaviour behaviour,
        TimeSpan? timeout = null,
        int maxAttempts = 5,
        int attempt = 1,
        IReadOnlyList<TimeSpan>? retryDelays = null) =>
        store.InsertForTest(
            new NewJob(
                "TimeoutJob",
                JsonSerializer.Serialize(new TimeoutJob(number, behaviour)),
                "default",
                maxAttempts: maxAttempts,
                retryDelays: retryDelays,
                timeout: timeout),
            JobState.Enqueued,
            attempt: attempt - 1);

    /// <summary>
    /// Moves the node's clock to exactly <paramref name="target"/>, a few seconds at a time, so the heartbeat keeps
    /// renewing the lease on the way.
    /// </summary>
    public static async Task AdvanceToAsync(this JobNode node, DateTimeOffset target)
    {
        while (node.Clock.GetUtcNow() < target)
        {
            var left = target - node.Clock.GetUtcNow();
            node.Clock.Advance(left < TimeSpan.FromSeconds(5) ? left : TimeSpan.FromSeconds(5));
            await Task.Delay(1, TestContext.Current.CancellationToken);
        }
    }

    /// <summary>Lets the node's background work catch up, in real time, without moving its clock.</summary>
    public static async Task SettleAsync()
    {
        for (var i = 0; i < 20; i++)
        {
            await Task.Delay(2, TestContext.Current.CancellationToken);
        }
    }
}
