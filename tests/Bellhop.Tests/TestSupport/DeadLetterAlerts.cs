using Bellhop.Events;
using Bellhop.Jobs;
using Bellhop.Notifications;
using Microsoft.Extensions.DependencyInjection;

namespace Bellhop.Tests.TestSupport;

/// <summary>
/// Combined worker and alerts nodes of an <see cref="AlertsLifecycle"/>, which dead-letter <see cref="SyncCrm"/> jobs
/// and fire the rules that watch dead-lettering for them, sending through a <see cref="LifecycleWebhook"/>.
/// </summary>
internal static class DeadLetterAlerts
{
    public const string Rule = "dead-letters";
    public const string Channel = "ops-hook";

    // Heartbeats every 15 s, so the worker's heartbeat wait is never taken for the alerts duty's 20 s one.
    private static readonly TimeSpan NodeLostAfter = TimeSpan.FromSeconds(45);

    private static readonly TimeSpan Second = TimeSpan.FromSeconds(1);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>A rule that watches dead-lettering and sends through the webhook channel.</summary>
    public static NotificationRule DeadLetterRule(string name = Rule, TimeSpan? cooldown = null) => new()
    {
        Name = name,
        Trigger = NotificationTrigger.DeadLettered,
        Channel = Channel,
        Cooldown = cooldown ?? NotificationRule.DefaultCooldown,
    };

    /// <summary>The rules given, or <see cref="DeadLetterRule"/> when none are, and the webhook as their channel.</summary>
    public static Action<BellhopAlertsBuilder> Alerts(LifecycleWebhook webhook, params NotificationRule[] rules) => alerts =>
    {
        foreach (var rule in rules.Length == 0 ? [DeadLetterRule()] : rules)
        {
            alerts.AddRule(rule);
        }

        alerts.AddChannel(new NotificationChannel { Name = Channel, Type = NotificationChannelType.Webhook, Url = webhook.Url });
    };

    /// <summary>
    /// Starts a node with the alerts and the worker, which drains <paramref name="queues"/> (the default queue when null),
    /// or with Inline execution instead of the worker, and runs <see cref="SyncCrm"/> jobs.
    /// </summary>
    /// <param name="observed">True registers a <see cref="DeadLetterObserver"/>, which <see cref="Observer"/> gives.</param>
    public static Task<LifecycleNode> StartCombinedAsync(
        this AlertsLifecycle lifecycle,
        Action<BellhopAlertsBuilder> alerts,
        Action<BellhopOptions>? options = null,
        IDictionary<string, string?>? configuration = null,
        IReadOnlyList<string>? queues = null,
        bool observed = false,
        bool inline = false) =>
        lifecycle.StartNodeAsync(
            alerts,
            o =>
            {
                o.NodeLostAfter = NodeLostAfter;
                options?.Invoke(o);
            },
            b =>
            {
                if (inline)
                {
                    b.EnableInlineExecution();
                }
                else
                {
                    b.AddWorker(queues is null ? null : w => w.Queues = [.. queues]);
                }

                b.AddJob<SyncCrm, SyncCrmHandler>();
                if (observed)
                {
                    b.Services.AddSingleton<DeadLetterObserver>();
                    b.Services.AddSingleton<IJobEvents>(s => s.GetRequiredService<DeadLetterObserver>());
                }
            },
            configuration);

    /// <summary>The observer a node started with <c>observed</c> records its dead-letters in.</summary>
    public static DeadLetterObserver Observer(this LifecycleNode node) => node.Node.Host.Services.GetRequiredService<DeadLetterObserver>();

    public static NotificationDuty Duty(this LifecycleNode node) => node.Node.Host.Services.GetRequiredService<NotificationDuty>();

    /// <summary>The node's queue of dead-letters for its alerts, which tests can also add to under a token of their choice.</summary>
    public static DeadLetterNotifications Queue(this LifecycleNode node) => node.Node.Host.Services.GetRequiredService<DeadLetterNotifications>();

    /// <summary>
    /// The dead-letters the node's next pass fires the rules for, under the lease the node holds; none while it holds
    /// none. As a pass does, the read discards those queued under any other lease.
    /// </summary>
    public static IReadOnlyList<JobId> Queued(this LifecycleNode node) =>
        node.Duty().HeldLease is { } lease ? node.Queue().Peek(lease.Token, DeadLetterNotifications.Capacity) : [];

    /// <summary>The deliveries the node's firings created, in order, each as the store decided it at its creation.</summary>
    public static IReadOnlyList<NotificationDelivery> Created(this LifecycleNode node) =>
        [.. node.Store.Firings.Select(f => f.Created).OfType<NotificationDelivery>()];

    /// <summary>Enqueues a sync-crm job with one attempt, unless the options say otherwise, through the node's client.</summary>
    public static async Task<JobId> EnqueueSyncCrmAsync(this LifecycleNode node, SyncCrm? job = null, EnqueueOptions? options = null) =>
        (await node.Node.Client.EnqueueAsync(job ?? new SyncCrm(), options ?? new EnqueueOptions { MaxAttempts = 1 }, Ct)).JobId;

    /// <summary>Requeues a dead-lettered job through the node's client, as an operator does.</summary>
    public static async Task RequeueAsync(this LifecycleNode node, JobId id) =>
        (await node.Node.Client.RequeueAsync(id, Ct)).Should().BeTrue("job {0} is dead-lettered, so it can be requeued", id);

    /// <summary>
    /// Moves the clock on one second, and waits until the alerts nodes wait again and the node's claim loop has gone back
    /// to waiting for its next poll, with its claims for that second made. A claim loop that was between two polls when
    /// this began is waiting after it too, so the next step wakes it.
    /// </summary>
    public static async Task StepWorkerAsync(this AlertsLifecycle lifecycle, LifecycleNode node)
    {
        var waits = node.Store.WorkWaits;
        await lifecycle.StepAsync(Second);
        await Eventually.Async(() => node.Store.WorkWaits > waits, "the node's claim loop waits for its next poll again");
    }

    /// <summary>
    /// Steps the worker twice, so the claims of the second step began after this call did and took every job of the node's
    /// queues enqueued before it.
    /// </summary>
    public static async Task RunClaimsAsync(this AlertsLifecycle lifecycle, LifecycleNode node)
    {
        await lifecycle.StepWorkerAsync(node);
        await lifecycle.StepWorkerAsync(node);
    }

    /// <summary>
    /// Lets the node's worker claim a job enqueued or requeued before this call, whose handler fails without waiting for
    /// the clock, and waits until the node has raised this dead-letter of it, which it hands to its alerts first. The node
    /// must have been started observed.
    /// </summary>
    public static async Task DeadLetterAsync(this AlertsLifecycle lifecycle, LifecycleNode node, JobId id)
    {
        await lifecycle.RunClaimsAsync(node);
        await Eventually.Async(
            () => lifecycle.Store.Job(id).State == JobState.DeadLettered
                && node.Observer().DeadLettered.Count(d => d == id) == lifecycle.Store.History(id).Count(t => t.To == JobState.DeadLettered),
            $"the node raised job {id}'s latest dead-letter");
    }

    /// <summary>
    /// Moves the clock on a second at a time, only while the alerts nodes wait for their next pass, until the node made two
    /// more store calls of a kind, so at least one of them began after this call did.
    /// </summary>
    public static Task RunTwoMoreCallsAsync(this AlertsLifecycle lifecycle, Func<int> calls, string what)
    {
        var before = calls();
        return Eventually.Async(() => calls() >= before + 2, what, () =>
        {
            if (lifecycle.IsParked())
            {
                lifecycle.Clock.Advance(Second);
            }
        });
    }

    /// <summary>Every delivery in the store, oldest first, read synchronously for conditions that poll the store.</summary>
    public static IReadOnlyList<NotificationDelivery> Deliveries(this AlertsLifecycle lifecycle) =>
        lifecycle.Store.GetNotificationDeliveriesAsync(0, 10_000, CancellationToken.None).GetAwaiter().GetResult();

    /// <summary>The deliveries whose subject is the job's id, oldest first.</summary>
    public static IReadOnlyList<NotificationDelivery> DeliveriesFor(this AlertsLifecycle lifecycle, JobId id) =>
        [.. lifecycle.Deliveries().Where(d => d.Subject == id.Value)];

    /// <summary>
    /// Moves the clock on until the job is dead-lettered and the rules have fired <paramref name="count"/> deliveries in
    /// all for it, and then until every node waits again.
    /// </summary>
    public static Task RunUntilFiredAsync(this AlertsLifecycle lifecycle, JobId id, int count = 1, TimeSpan? limit = null) =>
        lifecycle.RunUntilAsync(
            () => lifecycle.DeliveriesFor(id).Count >= count, $"{count} deliveries were created for job {id}", limit ?? TimeSpan.FromMinutes(2));

    /// <summary>Moves the clock on until every running node's alerts duty has run <paramref name="passes"/> more passes.</summary>
    public static async Task RunPassesAsync(this AlertsLifecycle lifecycle, int passes)
    {
        await lifecycle.ParkedAsync();
        var before = lifecycle.Running.Select(n => (Node: n, Waits: Passes(n))).ToList();
        await lifecycle.RunUntilAsync(
            () => before.TrueForAll(b => Passes(b.Node) >= b.Waits + passes),
            $"every alerts duty ran {passes} more passes",
            TimeSpan.FromSeconds(20) * (passes + 1));
    }

    // A pass ends by starting the wait for the next one.
    private static int Passes(LifecycleNode node) => node.Waits.WaitsOf(node.Interval).Count;
}
