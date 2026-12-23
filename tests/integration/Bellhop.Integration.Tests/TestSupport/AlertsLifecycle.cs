using Bellhop.Notifications;
using Bellhop.Storage;
using Bellhop.Storage.Conformance.Checks;
using Microsoft.Extensions.Time.Testing;

namespace Bellhop.Tests.TestSupport;

/// <summary>
/// Alerts nodes on one in-memory store, all on one fake clock that is also the store's, so a backoff the store sets comes
/// due as the nodes' polls pass. The test moves the clock only while every running node waits for its next pass, so each
/// pass runs at one instant of the clock and what it sends is stamped with that instant.
/// </summary>
internal sealed class AlertsLifecycle : IAsyncDisposable
{
    /// <summary>The host every node's allowlist names: the loopback address <see cref="LocalHttpServer"/> listens on.</summary>
    public const string Loopback = "127.0.0.1";

    private static readonly TimeSpan _step = TimeSpan.FromSeconds(1);

    private readonly List<LifecycleNode> _running = [];

    public AlertsLifecycle()
    {
        Store = new InMemoryJobStore(Clock);
    }

    public FakeTimeProvider Clock { get; } = new(JobNode.Start);

    public InMemoryJobStore Store { get; }

    public FakeHostResolver Resolver { get; } = new();

    public DateTimeOffset Now => Clock.GetUtcNow();

    public IReadOnlyList<LifecycleNode> Running => _running;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>
    /// Starts an alerts node whose allowlist is <see cref="Loopback"/>, and waits until its loops wait for their next pass:
    /// a node that finds the lease free has taken it then.
    /// </summary>
    /// <param name="alerts">Defines the node's rules and channels.</param>
    /// <param name="options">Changes the node's options after the allowlist is set.</param>
    /// <param name="configure">Changes the node's registration further, such as its services.</param>
    /// <param name="configuration">The node's configuration, such as Bellhop options set there.</param>
    public async Task<LifecycleNode> StartNodeAsync(
        Action<BellhopAlertsBuilder> alerts,
        Action<BellhopOptions>? options = null,
        Action<BellhopBuilder>? configure = null,
        IDictionary<string, string?>? configuration = null)
    {
        var node = LifecycleNode.Create(Store, Clock, Resolver, configuration, b =>
        {
            b.Configure(o =>
            {
                o.DestinationAllowlist = [Loopback];
                options?.Invoke(o);
            });
            b.AddAlerts(alerts);
            configure?.Invoke(b);
        });
        await node.Node.Host.StartAsync(Ct);
        _running.Add(node);
        await ParkedAsync();
        return node;
    }

    /// <summary>Stops the node, as a graceful stop does, or as what is left of a crash once its store calls fail.</summary>
    public async Task StopNodeAsync(LifecycleNode node)
    {
        _running.Remove(node);
        await node.DisposeAsync();
    }

    /// <summary>Moves the clock on by <paramref name="by"/> at once, and waits until the running nodes wait again.</summary>
    /// <param name="senders">False waits for the nodes' duties only, as while a send is held.</param>
    public async Task StepAsync(TimeSpan by, bool senders = true)
    {
        Clock.Advance(by);
        await ParkedAsync(senders);
    }

    /// <summary>Moves the clock on a second at a time, for <paramref name="span"/>.</summary>
    public async Task RunAsync(TimeSpan span, bool senders = true)
    {
        var end = Now + span;
        while (Now < end)
        {
            await StepAsync(_step, senders);
        }
    }

    /// <summary>
    /// Moves the clock on a second at a time until the condition holds, at most <paramref name="limit"/>, and then waits
    /// until the nodes wait again, so what the pass that met the condition writes and logs has landed.
    /// </summary>
    public async Task RunUntilAsync(Func<bool> condition, string what, TimeSpan limit, bool senders = true)
    {
        await RunUntilHeldAsync(condition, what, limit, senders);
        await ParkedAsync(senders);
    }

    /// <summary>
    /// Moves the clock on a second at a time until the condition holds, at most <paramref name="limit"/>. After each
    /// second it waits until the nodes wait again or the condition holds, so a condition met in the middle of a pass, such
    /// as a request a channel holds having arrived, stops the clock there.
    /// </summary>
    public async Task RunUntilHeldAsync(Func<bool> condition, string what, TimeSpan limit, bool senders = true)
    {
        var end = Now + limit;
        while (!condition())
        {
            if (Now >= end)
            {
                throw new TimeoutException($"{limit} passed on the clock before {what}.");
            }

            Clock.Advance(_step);
            await Eventually.Async(() => condition() || IsParked(senders), $"every alerts node waits for its next pass, or {what}");
        }
    }

    /// <summary>Waits, in real time, until every running node's loops wait for their next pass.</summary>
    public Task ParkedAsync(bool senders = true) => Eventually.Async(() => IsParked(senders), "every alerts node waits for its next pass");

    /// <summary>Whether every running node's loops wait for their next pass; the senders' only when <paramref name="senders"/> is true.</summary>
    public bool IsParked(bool senders = true) => _running.TrueForAll(n => n.IsParked(senders));

    public async Task<NotificationLease> LeaseAsync() =>
        await Store.GetNotificationLeaseAsync(Ct) ?? throw new InvalidOperationException("No node holds the notification lease.");

    /// <summary>Creates a pending delivery under the lease held now, as the holder's rules would.</summary>
    public async Task<NotificationDelivery> CreateDeliveryAsync(string rule, string subject = "job-1")
    {
        var lease = await LeaseAsync();
        return await Store.CreateNotificationDeliveryAsync(lease.Token, new NewNotificationDelivery { Rule = rule, Subject = subject }, Ct)
            ?? throw new InvalidOperationException("The store refused the delivery.");
    }

    /// <summary>
    /// Rewrites a pending delivery under the lease held now, with the attempts given and due at once, as a node that made
    /// those attempts would leave it once their backoff had passed.
    /// </summary>
    public async Task<NotificationDelivery> SetAttemptsAsync(long id, int attempts)
    {
        var lease = await LeaseAsync();
        return await Store.UpdateNotificationDeliveryAsync(
            lease.Token, new NotificationDeliveryUpdate { Id = id, State = NotificationDeliveryState.Pending, Attempts = attempts }, Ct)
            ?? throw new InvalidOperationException($"The store refused to rewrite delivery {id}.");
    }

    /// <summary>Reads the delivery synchronously, for conditions that poll the store.</summary>
    public NotificationDelivery Delivery(long id) =>
        Store.AllDeliveriesAsync(CancellationToken.None).GetAwaiter().GetResult().SingleOrDefault(delivery => delivery.Id == id)
        ?? throw new InvalidOperationException($"The store has no delivery {id}.");

    public async ValueTask DisposeAsync()
    {
        foreach (var node in _running)
        {
            node.Store.HoldDeliveryUpdate = null;
            node.Store.AfterDeliveryUpdate = null;
            await node.DisposeAsync();
        }

        _running.Clear();
    }
}
