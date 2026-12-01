using System.Diagnostics.Metrics;
using Bellhop.Http;
using Bellhop.Notifications;
using Bellhop.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Time.Testing;

namespace Bellhop.Tests.TestSupport;

/// <summary>
/// One alerts node of an <see cref="AlertsLifecycle"/>: a <see cref="JobNode"/> with the alerts registration and no client
/// or worker, on the lifecycle's store and clock, whose loops' waits are recorded, whose name resolution the lifecycle's
/// resolver answers, and whose Bellhop meter is listened to.
/// </summary>
internal sealed class LifecycleNode : IAsyncDisposable
{
    private LifecycleNode(JobNode node, LoopWaitClock waits)
    {
        Node = node;
        Waits = waits;
        Metrics = new RecordingMeterListener(node.Host.Services.GetRequiredService<IMeterFactory>());
        Id = node.Id;
        Interval = node.Host.Services.GetRequiredService<NotificationDuty>().Interval;
    }

    public JobNode Node { get; }

    /// <summary>The waits the node's loops started on the shared clock.</summary>
    public LoopWaitClock Waits { get; }

    /// <summary>The store as this node sees it: it counts, fails and holds this node's calls only.</summary>
    public ObservedStore Store => Node.Store;

    public RecordingMeterListener Metrics { get; }

    /// <summary>The node's id, which stays readable once the node has stopped.</summary>
    public string Id { get; }

    /// <summary>How often the node's notification duty runs a pass, which renews the lease.</summary>
    public TimeSpan Interval { get; }

    /// <summary>The deliveries this node marked failed, by the Bellhop meter.</summary>
    public double FailedCount => Metrics.Sum("bellhop.notifications.failed");

    /// <summary>
    /// Whether the node's loops all wait for their next pass: the duty always, and the sender too unless
    /// <paramref name="sender"/> is false, as while one of its sends is held.
    /// </summary>
    public bool IsParked(bool sender) => Waits.IsWaiting(Interval) && (!sender || SenderHeld || Waits.IsWaiting(NotificationSender.PollInterval));

    /// <summary>True while the test holds one of this node's sends, so the lifecycle waits for its duty only.</summary>
    public bool SenderHeld { get; set; }

    public IReadOnlyList<LogEntry> Logged(string eventName) => Node.Logged(eventName);

    /// <summary>Everything the node logged, at every level.</summary>
    public IReadOnlyList<LogEntry> Logs() => [.. Node.Logs.Entries];

    public static LifecycleNode Create(
        IJobStore store, FakeTimeProvider clock, FakeHostResolver resolver, IDictionary<string, string?>? configuration, Action<BellhopBuilder> configure)
    {
        var waits = new LoopWaitClock(clock);
        var node = JobNode.Create(
            store,
            client: false,
            configuration: configuration,
            nodeClock: clock,
            configure: b =>
            {
                b.Services.Replace(ServiceDescriptor.Singleton<TimeProvider>(waits));
                b.Services.Replace(ServiceDescriptor.Singleton<IHostResolver>(resolver));
                configure(b);
            });
        return new LifecycleNode(node, waits);
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await Node.DisposeAsync();
        }
        finally
        {
            Metrics.Dispose();
        }
    }
}
