using System.Data;
using Bellhop.Jobs;
using Bellhop.Nodes;
using Bellhop.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace Bellhop.Tests.TestSupport;

/// <summary>
/// A started host with the client, and the worker when asked, on a store the test gives it. Its own clock is a fake
/// that only the test moves, and everything it logs, at every level, is captured.
/// </summary>
internal sealed class JobNode : IAsyncDisposable
{
    public static readonly DateTimeOffset Start = ConformanceTime.Start;

    /// <summary>The queue a worker started without claims drains: no test job is ever in it.</summary>
    public const string NoClaimsQueue = "no-jobs-here";

    private JobNode(IHost host, ObservedStore store, FakeTimeProvider clock, TimerRecordingClock? timers, CapturingLoggerProvider logs)
    {
        Host = host;
        Store = store;
        Clock = clock;
        Timers = timers;
        Logs = logs;
    }

    public IHost Host { get; }

    /// <summary>The store as this node sees it; it counts this node's calls.</summary>
    public ObservedStore Store { get; }

    /// <summary>The node's own clock, which paces the worker but decides no due time.</summary>
    public FakeTimeProvider Clock { get; }

    /// <summary>The timers the node started on its clock, when it was built to record them; null otherwise.</summary>
    public TimerRecordingClock? Timers { get; }

    public CapturingLoggerProvider Logs { get; }

    public IJobClient Client => Host.Services.GetRequiredService<IJobClient>();

    public TimeSpan PollInterval => Host.Services.GetRequiredService<IOptions<BellhopOptions>>().Value.PollInterval;

    public TimeSpan LeaseDuration => Host.Services.GetRequiredService<IOptions<BellhopOptions>>().Value.LeaseDuration;

    /// <summary>How often the worker sends a heartbeat and runs the Unroutable sweep.</summary>
    public TimeSpan HeartbeatInterval => HeartbeatDuty.IntervalFor(Host.Services.GetRequiredService<IOptions<BellhopOptions>>().Value);

    /// <summary>The node's id, as claims and transitions record it.</summary>
    public string Id => Host.Services.GetRequiredService<NodeIdentity>().Id;

    /// <param name="claims">
    /// False gives the worker only <see cref="NoClaimsQueue"/> to drain, so it runs its duties but claims no job.
    /// </param>
    /// <param name="nodeClock">The node's clock, such as one that can fail; a new fake set to <paramref name="clock"/> when null.</param>
    /// <param name="recordTimers">True records every timer the node starts, in <see cref="Timers"/>.</param>
    /// <param name="nameTimerStarters">
    /// True records the timers as <paramref name="recordTimers"/> does, each with the core type that started it, for
    /// <see cref="TimerRecordingClock.StartedBy"/>.
    /// </param>
    /// <param name="attributedJob">
    /// False leaves out <see cref="AttributedJob"/> and the recurring job it declares, for nodes of several namespaces on
    /// one store, where a recurring job name is one namespace's.
    /// </param>
    /// <param name="present">
    /// Gives the host another store over the observed one, such as one that adds an interface the host looks for; the
    /// observed store itself when null.
    /// </param>
    public static async Task<JobNode> StartAsync(
        IJobStore store,
        bool worker = false,
        bool client = true,
        Action<BellhopBuilder>? configure = null,
        IDictionary<string, string?>? configuration = null,
        DateTimeOffset? clock = null,
        bool claims = true,
        FakeTimeProvider? nodeClock = null,
        bool recordTimers = false,
        bool attributedJob = true,
        Func<ObservedStore, IJobStore>? present = null,
        bool nameTimerStarters = false)
    {
        var node = Create(store, worker, client, configure, configuration, clock, claims, nodeClock, recordTimers, attributedJob, present, nameTimerStarters);
        await node.Host.StartAsync(TestContext.Current.CancellationToken);
        return node;
    }

    /// <summary>Builds the node without starting it.</summary>
    public static JobNode Create(
        IJobStore store,
        bool worker = false,
        bool client = true,
        Action<BellhopBuilder>? configure = null,
        IDictionary<string, string?>? configuration = null,
        DateTimeOffset? clock = null,
        bool claims = true,
        FakeTimeProvider? nodeClock = null,
        bool recordTimers = false,
        bool attributedJob = true,
        Func<ObservedStore, IJobStore>? present = null,
        bool nameTimerStarters = false)
    {
        var observed = store as ObservedStore ?? new ObservedStore(store);
        nodeClock ??= new FakeTimeProvider(clock ?? Start);
        var timers = recordTimers || nameTimerStarters ? new TimerRecordingClock(nodeClock, nameTimerStarters) : null;
        var logs = new CapturingLoggerProvider();
        var builder = HostingTesting.Builder(configuration);
        builder.Logging.AddProvider(logs);
        builder.Logging.AddFilter<CapturingLoggerProvider>(null, LogLevel.Trace);
        builder.Services.AddSingleton<TimeProvider>(timers ?? (TimeProvider)nodeClock);
        builder.Services.AddBellhop(bellhop =>
        {
            bellhop.UseStore(present?.Invoke(observed) ?? observed)
                .AddJob<PlainJob, PlainJobHandler>()
                .AddJob<BlobJob, NoopHandler<BlobJob>>()
                .AddJob<SendWelcomeEmail, NoopHandler<SendWelcomeEmail>>();
            if (attributedJob)
            {
                bellhop.AddJob<AttributedJob, NoopHandler<AttributedJob>>();
            }

            bellhop.AddJob<BareJob, NoopHandler<BareJob>>();
            if (worker)
            {
                bellhop.AddWorker(claims ? null : o => o.Queues = [NoClaimsQueue]);
            }
            else if (client)
            {
                bellhop.AddClient();
            }

            configure?.Invoke(bellhop);
        });

        return new JobNode(builder.Build(), observed, nodeClock, timers, logs);
    }

    public IReadOnlyList<LogEntry> Logged(string eventName) => [.. Logs.Entries.Where(e => e.EventId.Name == eventName)];

    /// <summary>
    /// Moves the node's clock on until two more promotion passes have reached the store, so at least one of them read
    /// the store's clock after this call began.
    /// </summary>
    public Task RunPromotionAsync() => RunPromotionAsync([this]);

    public static Task RunPromotionAsync(IReadOnlyList<JobNode> nodes) =>
        RunTwoMorePassesAsync(nodes, n => n.Store.PromoteCalls, n => n.PollInterval, "every worker node ran promotion");

    /// <summary>
    /// Moves the node's clock on until two more lease recovery passes have reached the store, so at least one of them
    /// read the store's clock after this call began.
    /// </summary>
    public Task RunRecoveryAsync() => RunRecoveryAsync([this]);

    public static Task RunRecoveryAsync(IReadOnlyList<JobNode> nodes) =>
        RunTwoMorePassesAsync(nodes, n => n.Store.RecoverCalls, n => n.PollInterval, "every worker node ran lease recovery");

    /// <summary>
    /// Moves each node's clock on until two more Unroutable sweeps of each have reached the store, so at least one whole
    /// pass, its heartbeat included, began after this call did.
    /// </summary>
    public Task RunHeartbeatsAsync() => RunHeartbeatsAsync([this]);

    public static Task RunHeartbeatsAsync(IReadOnlyList<JobNode> nodes) =>
        RunTwoMorePassesAsync(nodes, n => n.Store.SweepCalls, n => n.HeartbeatInterval, "every worker node ran a whole heartbeat pass");

    /// <summary>
    /// Moves the node's clock on until three more recurring trigger passes have read the due jobs, so at least one whole
    /// pass, its writes included, read them after this call began: a pass writes after it reads.
    /// </summary>
    public Task RunTriggersAsync() => RunTriggersAsync([this]);

    public static Task RunTriggersAsync(IReadOnlyList<JobNode> nodes) =>
        RunMorePassesAsync(nodes, n => n.Store.DueReads, n => n.PollInterval, "every worker node ran a whole recurring trigger pass", more: 3);

    /// <summary>
    /// Moves on the clock of each node that has not yet made two more calls, and only of those, so a node that has made
    /// them is left waiting for its next pass while a slower one catches up, and is idle when this returns.
    /// </summary>
    private static Task RunTwoMorePassesAsync(IReadOnlyList<JobNode> nodes, Func<JobNode, int> calls, Func<JobNode, TimeSpan> interval, string what) =>
        RunMorePassesAsync(nodes, calls, interval, what, more: 2);

    private static Task RunMorePassesAsync(
        IReadOnlyList<JobNode> nodes, Func<JobNode, int> calls, Func<JobNode, TimeSpan> interval, string what, int more)
    {
        var before = nodes.Select(calls).ToList();
        bool Done(int i) => calls(nodes[i]) >= before[i] + more;
        return Eventually.Async(
            () => Enumerable.Range(0, nodes.Count).All(Done),
            what,
            () =>
            {
                for (var i = 0; i < nodes.Count; i++)
                {
                    if (!Done(i))
                    {
                        nodes[i].Clock.Advance(interval(nodes[i]));
                    }
                }
            });
    }

    /// <summary>Moves the node's clock on until two more heartbeats, failed or not, have reached the store.</summary>
    public Task RunHeartbeatsOrFailuresAsync()
    {
        var before = Store.HeartbeatCalls;
        return Eventually.Async(() => Store.HeartbeatCalls >= before + 2, "the node tried two more heartbeats", () => Clock.Advance(HeartbeatInterval));
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await Host.StopAsync(CancellationToken.None);
        }
        finally
        {
            Host.Dispose();
        }
    }
}
