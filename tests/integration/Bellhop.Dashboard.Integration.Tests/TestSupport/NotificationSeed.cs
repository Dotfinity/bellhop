using Bellhop.Notifications;
using Bellhop.Storage;

namespace Bellhop.Dashboard.Tests.TestSupport;

/// <summary>
/// Writes notification rules and deliveries to a store through its lease-checked API, as the node that holds the
/// notification lease would: <see cref="AsHolderAsync{T}"/> takes the free lease as <see cref="Node"/>, runs the writes
/// under its token and releases it, so no node holds it afterwards.
/// </summary>
internal static class NotificationSeed
{
    /// <summary>The node the seeded lease is taken by, and so the node of the deliveries it writes.</summary>
    public const string Node = "alerts-seed";

    // Far past every move of the clock a test makes, so the lease never ends between two writes.
    private static readonly TimeSpan _leaseDuration = TimeSpan.FromDays(1);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Runs <paramref name="write"/> with the token of a lease taken for it.</summary>
    public static async Task<T> AsHolderAsync<T>(IJobStore store, Func<string, Task<T>> write, string node = Node)
    {
        var lease = await store.TakeNotificationLeaseAsync(node, _leaseDuration, Ct)
            ?? throw new InvalidOperationException("Another node holds the notification lease, so nothing can be seeded.");
        try
        {
            return await write(lease.Token);
        }
        finally
        {
            await store.ReleaseNotificationLeaseAsync(lease.Token, Ct);
        }
    }

    /// <summary>Publishes the rules, each from code, as a holder's start does.</summary>
    public static Task PublishAsync(IJobStore store, params NotificationRule[] rules) =>
        AsHolderAsync(store, async token =>
        {
            var published = rules.Select(r => new PublishedNotificationRule(r, NotificationRuleOrigin.Code, OverridesConfiguration: false)).ToList();
            (await store.PublishNotificationRulesAsync(token, published, Ct)).Should().BeTrue("the seed holds the lease");
            return published;
        });

    /// <summary>A rule of the dead-lettered trigger, which reads no setting.</summary>
    public static NotificationRule Rule(string name, string channel = "ops-mail") =>
        new() { Name = name, Trigger = NotificationTrigger.DeadLettered, Channel = channel };

    public static async Task<NotificationDelivery> CreateAsync(
        IJobStore store,
        string token,
        string rule,
        string subject,
        NotificationDeliveryState state = NotificationDeliveryState.Pending,
        bool isTest = false,
        bool isDigest = false)
    {
        var created = await store.CreateNotificationDeliveryAsync(
            token, new NewNotificationDelivery { Rule = rule, Subject = subject, State = state, IsTest = isTest, IsDigest = isDigest }, Ct);
        return created ?? throw new InvalidOperationException("The store refused the delivery, so the seed no longer holds the lease.");
    }

    /// <summary>Writes a pending delivery's outcome: still pending after a retry delay, sent or failed.</summary>
    public static async Task<NotificationDelivery> WriteAsync(
        IJobStore store, string token, long id, NotificationDeliveryState state, int attempts, string? error = null, TimeSpan retryAfter = default)
    {
        var written = await store.UpdateNotificationDeliveryAsync(
            token,
            new NotificationDeliveryUpdate { Id = id, State = state, Attempts = attempts, LastError = error, RetryAfter = retryAfter },
            Ct);
        return written ?? throw new InvalidOperationException($"The store refused to write delivery {id}: it is not pending, or the lease was lost.");
    }
}
