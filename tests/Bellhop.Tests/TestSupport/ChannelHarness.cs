using System.Diagnostics.Metrics;
using Bellhop.Hosting;
using Bellhop.Http;
using Bellhop.Notifications;
using Bellhop.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Bellhop.Tests.TestSupport;

/// <summary>
/// A running alerts node, with no client or worker, that holds the notification lease on an in-memory store and sends
/// through the channels the test defines. The node's fake clock paces only the sender's polls and the webhook timeout;
/// the store's own clock, which only the test moves, decides when a delivery is due and keeps the lease from expiring.
/// Name resolution is the test's (<see cref="Resolver"/>), and the Bellhop meter of the node is recorded.
/// </summary>
/// <remarks>
/// A webhook attempt does real loopback I/O while the 10 s request timeout runs on the node's clock, so an attempt moves
/// that clock only until the attempt is claimed, at most one poll past it, and then waits for the outcome in real time.
/// </remarks>
internal sealed class ChannelHarness : IAsyncDisposable
{
    /// <summary>How often the sender reads the due deliveries.</summary>
    public static readonly TimeSpan SenderPoll = TimeSpan.FromSeconds(5);

    /// <summary>The node that requests test deliveries, as a dashboard node would.</summary>
    public const string DashboardNode = "dashboard-node";

    // Sent, retrying, failed, unrecorded and write failed: every attempt ends in exactly one of them.
    private static readonly int[] _outcomeEvents = [1066, 1067, 1068, 1069, 1073];

    private ChannelHarness(JobNode node, InMemoryJobStore store, ManualClock storeClock, FakeHostResolver resolver, RecordingMeterListener metrics)
    {
        Node = node;
        Store = store;
        StoreClock = storeClock;
        Resolver = resolver;
        Metrics = metrics;
    }

    public JobNode Node { get; }

    public InMemoryJobStore Store { get; }

    public ManualClock StoreClock { get; }

    public FakeHostResolver Resolver { get; }

    public RecordingMeterListener Metrics { get; }

    /// <summary>A DeadLettered rule that notifies the channel, with the template when one is given.</summary>
    public static NotificationRule Rule(string name, string channel, string? template = null) =>
        new() { Name = name, Trigger = NotificationTrigger.DeadLettered, Channel = channel, Template = template };

    /// <summary>A channel of the type posting to the URL; a Logger channel when <paramref name="url"/> is null.</summary>
    public static NotificationChannel Channel(string name, NotificationChannelType type, Uri? url, string? clientName = null) =>
        clientName is null ? new() { Name = name, Type = type, Url = url } : new() { Name = name, Type = type, Url = url, ClientName = clientName };

    /// <summary>
    /// Starts the node and waits until it holds the lease and has published its rules. <paramref name="configure"/> runs
    /// after the alerts registration, so an HttpClient registration it makes comes after the default one.
    /// </summary>
    /// <param name="allowlist">The DestinationAllowlist; left empty, the default, when null.</param>
    public static async Task<ChannelHarness> StartAsync(
        IReadOnlyList<NotificationChannel> channels,
        IReadOnlyList<NotificationRule> rules,
        IReadOnlyList<string>? allowlist = null,
        int? maxRedirects = null,
        int? maxAttempts = null,
        Action<BellhopBuilder>? configure = null,
        IDictionary<string, string?>? configuration = null)
    {
        var storeClock = new ManualClock(JobNode.Start);
        var store = new InMemoryJobStore(storeClock);
        var resolver = new FakeHostResolver();
        var node = JobNode.Create(store, client: false, configuration: configuration, configure: b =>
        {
            b.AddAlerts(a =>
            {
                foreach (var rule in rules)
                {
                    a.AddRule(rule);
                }

                foreach (var channel in channels)
                {
                    a.AddChannel(channel);
                }
            });
            b.Configure(o =>
            {
                o.DestinationAllowlist = allowlist ?? o.DestinationAllowlist;
                o.MaxRedirects = maxRedirects ?? o.MaxRedirects;
                o.NotificationMaxAttempts = maxAttempts ?? o.NotificationMaxAttempts;
            });
            configure?.Invoke(b);
            b.Services.Replace(ServiceDescriptor.Singleton<IHostResolver>(resolver));
        });
        var metrics = new RecordingMeterListener(node.Host.Services.GetRequiredService<IMeterFactory>());
        var harness = new ChannelHarness(node, store, storeClock, resolver, metrics);
        try
        {
            await node.Host.StartAsync(TestContext.Current.CancellationToken);
            if (rules.Count > 0)
            {
                await Eventually.Async(
                    () => harness.Duty.HeldLease is not null && store.GetNotificationRulesAsync(CancellationToken.None).GetAwaiter().GetResult() is not null,
                    "the node holds the notification lease and published its rules");
            }

            return harness;
        }
        catch
        {
            await harness.DisposeAsync();
            throw;
        }
    }

    public NotificationDuty Duty => Node.Host.Services.GetRequiredService<NotificationDuty>();

    /// <summary>Requests a test delivery for the rule, as the dashboard does.</summary>
    public async Task<NotificationDelivery> RequestTestAsync(string rule) =>
        await Store.RequestNotificationTestAsync(rule, DashboardNode, TestContext.Current.CancellationToken)
            ?? throw new InvalidOperationException($"No published rule is named {rule}.");

    /// <summary>Creates a pending delivery for the rule and subject under the holder's lease, as the rules' evaluation will.</summary>
    public async Task<NotificationDelivery> CreateAsync(string rule, string subject)
    {
        var ct = TestContext.Current.CancellationToken;
        var lease = await Store.GetNotificationLeaseAsync(ct) ?? throw new InvalidOperationException("No node holds the notification lease.");
        return await Store.CreateNotificationDeliveryAsync(lease.Token, new NewNotificationDelivery { Rule = rule, Subject = subject }, ct)
            ?? throw new InvalidOperationException("The holder's lease did not let the delivery be created.");
    }

    /// <summary>The delivery as the store has it now.</summary>
    public NotificationDelivery Delivery(long id) =>
        Store.GetLatestNotificationDeliveriesAsync(null, 1000, CancellationToken.None).GetAwaiter().GetResult().SingleOrDefault(d => d.Id == id)
            ?? throw new InvalidOperationException($"The store has no delivery {id}.");

    public IReadOnlyList<NotificationDelivery> Deliveries() =>
        Store.GetLatestNotificationDeliveriesAsync(null, 1000, CancellationToken.None).GetAwaiter().GetResult();

    /// <summary>The entries that ended an attempt of the delivery: sent, retrying, failed, unrecorded or a failed write.</summary>
    public IReadOnlyList<LogEntry> Outcomes(long id) =>
        [.. Node.Logs.Entries.Where(e => _outcomeEvents.Contains(e.EventId.Id) && Equals(e.Value("DeliveryId"), id))];

    /// <summary>Lets the sender make one attempt at the delivery, and waits for its outcome.</summary>
    public async Task<NotificationDelivery> AttemptAsync(long id)
    {
        var mark = Outcomes(id).Count;
        await ClaimAsync(id);
        await OutcomeAsync(id, mark);
        return Delivery(id);
    }

    /// <summary>
    /// Moves the node's clock a poll at a time until the sender claimed the delivery's next attempt, or ended it without
    /// one; the send itself may still be in progress.
    /// </summary>
    public Task ClaimAsync(long id)
    {
        var (attempts, outcomes) = (Delivery(id).Attempts, Outcomes(id).Count);
        return Eventually.Async(
            () => Delivery(id).Attempts > attempts || Outcomes(id).Count > outcomes,
            $"the sender claimed an attempt at delivery {id}",
            () => Node.Clock.Advance(SenderPoll));
    }

    /// <summary>Waits, without moving any clock, until the delivery has more than <paramref name="mark"/> outcomes.</summary>
    public Task OutcomeAsync(long id, int mark) =>
        Eventually.Async(() => Outcomes(id).Count > mark, $"the attempt at delivery {id} ended");

    /// <summary>The failed deliveries counted on the node's meter for the rule and the channel.</summary>
    public double FailedCount(string rule, string channel) =>
        Metrics.Sum("bellhop.notifications.failed", m => Equals(m.Tags.GetValueOrDefault("bellhop.notification.rule"), rule)
            && Equals(m.Tags.GetValueOrDefault("bellhop.notification.channel"), channel));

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
