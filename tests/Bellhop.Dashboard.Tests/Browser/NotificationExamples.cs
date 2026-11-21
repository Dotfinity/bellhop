using Bellhop.Notifications;
using Bellhop.Storage;

namespace Bellhop.Dashboard.Tests.Browser;

/// <summary>
/// The notification rules the browser tests publish: one of each trigger, from code and from configuration, one that
/// replaces the configuration's rule, one with a template, and a channel name with no place to break, so the page is
/// checked with every kind of setting at every width.
/// </summary>
internal static class NotificationExamples
{
    /// <summary>The node that publishes them.</summary>
    public const string Node = "alerts-1";

    public static IReadOnlyList<PublishedNotificationRule> Rules { get; } =
    [
        Code(new NotificationRule
        {
            Name = "dead-letters",
            Trigger = NotificationTrigger.DeadLettered,
            Channel = "ops-mail",
            Template = "Job {subject} was dead-lettered after {attempts} attempts.",
        }, overridesConfiguration: true),
        Configured(new NotificationRule
        {
            Name = "failing-imports",
            Trigger = NotificationTrigger.FailureRate,
            Channel = "ops-alerts-webhook-production-eu-west-1",
            Threshold = 0.25,
            Window = TimeSpan.FromMinutes(5),
            Cooldown = TimeSpan.FromMinutes(30),
        }),
        Code(new NotificationRule
        {
            Name = "late-nightly-report",
            Trigger = NotificationTrigger.RecurringLate,
            Channel = "ops-mail",
            Tolerance = TimeSpan.FromMinutes(10),
        }),
        Configured(new NotificationRule { Name = "lost-node", Trigger = NotificationTrigger.NodeLost, Channel = "pager" }),
        Configured(new NotificationRule
        {
            Name = "mail-backlog",
            Trigger = NotificationTrigger.QueueDepth,
            Channel = "ops-chat",
            Threshold = 1000,
            Cooldown = TimeSpan.FromDays(1) + TimeSpan.FromHours(6),
        }),
        Code(new NotificationRule { Name = "retrying-payments", Trigger = NotificationTrigger.RepeatedFailures, Channel = "pager", Threshold = 3 }),
        Code(new NotificationRule
        {
            Name = "starved-tenant",
            Trigger = NotificationTrigger.ThrottleStarved,
            Channel = "ops-chat",
            Tolerance = TimeSpan.FromMinutes(15),
        }),
    ];

    /// <summary>A subject that would run a script if the page wrote it as markup.</summary>
    public const string MarkupSubject = "<img src=x onerror=\"window.__bellhopInjected=1\">";

    /// <summary>An error that would run a script if the page wrote it as markup.</summary>
    public const string MarkupError = "<script>window.__bellhopInjected=2</script> The channel answered 503.";

    /// <summary>The longest rule name, with no place to break.</summary>
    public static readonly string LongRule = new('r', NotificationRule.MaxNameLength);

    /// <summary>The longest subject, with no place to break.</summary>
    public static readonly string LongSubject = new('s', NewNotificationDelivery.MaxTextLength);

    /// <summary>The longest error, with no place to break.</summary>
    public static readonly string LongError = new('e', NotificationDeliveryUpdate.MaxErrorLength);

    /// <summary>
    /// Writes one delivery of each kind the lists show, as a lease holder would, while no node holds the lease: pending
    /// with no attempt, failed with markup in its subject and error, a sent digest with the longest rule and subject,
    /// failed with the longest error, suppressed, and pending again after a failed attempt. Oldest first.
    /// </summary>
    public static Task<NotificationDelivery[]> SeedDeliveriesAsync(IJobStore store) =>
        NotificationSeed.AsHolderAsync(store, async token =>
        {
            var pending = await NotificationSeed.CreateAsync(store, token, "dead-letters", "job-1");
            var markup = await NotificationSeed.CreateAsync(store, token, "dead-letters", MarkupSubject);
            markup = await NotificationSeed.WriteAsync(store, token, markup.Id, NotificationDeliveryState.Failed, 5, MarkupError);
            var digest = await NotificationSeed.CreateAsync(store, token, LongRule, LongSubject, isDigest: true);
            digest = await NotificationSeed.WriteAsync(store, token, digest.Id, NotificationDeliveryState.Sent, 1);
            var longest = await NotificationSeed.CreateAsync(store, token, "failing-imports", "imports", isTest: true);
            longest = await NotificationSeed.WriteAsync(store, token, longest.Id, NotificationDeliveryState.Failed, 5, LongError);
            var suppressed = await NotificationSeed.CreateAsync(store, token, "dead-letters", "job-5", NotificationDeliveryState.Suppressed);
            var retrying = await NotificationSeed.CreateAsync(store, token, "mail-backlog", "mail");
            retrying = await NotificationSeed.WriteAsync(
                store, token, retrying.Id, NotificationDeliveryState.Pending, 2, "The channel did not answer within 10 s.", TimeSpan.FromMinutes(2));
            return new[] { pending, markup, digest, longest, suppressed, retrying };
        });

    private static PublishedNotificationRule Code(NotificationRule rule, bool overridesConfiguration = false) =>
        new(rule, NotificationRuleOrigin.Code, overridesConfiguration);

    private static PublishedNotificationRule Configured(NotificationRule rule) => new(rule, NotificationRuleOrigin.Configuration, OverridesConfiguration: false);
}
