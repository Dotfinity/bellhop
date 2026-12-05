using System.Globalization;
using Bellhop.Hosting;
using Bellhop.Jobs;
using Bellhop.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Bellhop.Tests.Execution;

/// <summary>Worker nodes running timeout jobs, and the steps of a host stop that tests take one at a time.</summary>
internal static class ShutdownTesting
{
    /// <summary>A long job timeout, so no run in a shutdown test times out unless the test asks for it.</summary>
    public static readonly TimeSpan NoTimeout = TimeSpan.FromHours(1);

    /// <summary>
    /// A worker node with the timeout jobs registered on its own log, whose timers are recorded. A store clock given
    /// follows the node's clock.
    /// </summary>
    public static JobNode CreateWorker(
        IJobStore store,
        TimeoutLog log,
        FollowingClock? storeClock = null,
        Action<BellhopBuilder>? configure = null,
        IDictionary<string, string?>? configuration = null,
        bool claims = true)
    {
        var node = JobNode.Create(
            store,
            worker: true,
            configure: b =>
            {
                b.AddTimeoutJobs(log);
                configure?.Invoke(b);
            },
            configuration: configuration,
            claims: claims,
            recordTimers: true);
        if (storeClock is not null)
        {
            storeClock.Source = node.Clock;
        }

        return node;
    }

    /// <summary>The Bellhop:ShutdownTimeout setting, in configuration.</summary>
    public static Dictionary<string, string?> ShutdownTimeout(int seconds) =>
        new() { ["Bellhop:ShutdownTimeout"] = TimeSpan.FromSeconds(seconds).ToString("c", CultureInfo.InvariantCulture) };

    /// <summary>
    /// Starts the host's stop on a node built by <see cref="CreateWorker"/>, and returns once the node is draining and
    /// has started its wait of ShutdownTimeout for its jobs, or has stopped, with the node's time when the stop began.
    /// </summary>
    /// <remarks>
    /// The node works out how long to wait before it starts the wait, after its duties have stopped. A test that moved
    /// the clock in between would push the wait's end out by as much, so the clock must stand still until then. The
    /// heartbeat duty's stop, which comes first, limits its record of the stop with a timer as long as a ShutdownTimeout
    /// of 5 seconds, so a timer that limits a call is never taken for the wait.
    /// </remarks>
    public static async Task<(Task Stop, DateTimeOffset At)> BeginStopAsync(this JobNode node, CancellationToken? ct = null)
    {
        var timers = node.Timers ?? throw new InvalidOperationException("Build the node with CreateWorker, which records its timers.");
        var shutdownTimeout = node.Host.Services.GetRequiredService<IOptions<BellhopOptions>>().Value.ShutdownTimeout;
        var before = timers.Timers.Count;
        var at = node.Clock.GetUtcNow();
        var token = ct ?? TestContext.Current.CancellationToken;
        var stop = Task.Run(() => node.Host.StopAsync(token), CancellationToken.None);
        await Eventually.Async(
            () => stop.IsCompleted
                || (node.Host.Node().State == NodeState.Draining
                    && timers.Timers.Skip(before).Any(t => t.StartedAt == at && t.DueTime == shutdownTimeout && !t.LimitsACall)),
            "the node began to wait for its jobs");
        return (stop, at);
    }

    /// <summary>Waits, in real time and without moving the clock, until the host's stop has completed.</summary>
    public static async Task StoppedAsync(this Task stop)
    {
        await Eventually.Async(() => stop.IsCompleted, "the node stopped");
        await stop;
    }

    /// <summary>A timeout job stored as enqueued, before the node starts, so its worker claims it as it starts.</summary>
    public static JobId Insert(
        this ObservedStore store,
        int number,
        TimeoutBehaviour behaviour,
        TimeSpan? timeout = null,
        int maxAttempts = 5,
        int attempt = 1) =>
        ((InMemoryJobStore)store.Inner).InsertTimeoutJob(number, behaviour, timeout ?? NoTimeout, maxAttempts, attempt);
}
