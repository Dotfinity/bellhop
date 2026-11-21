using Bellhop.Notifications;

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

    private static PublishedNotificationRule Code(NotificationRule rule, bool overridesConfiguration = false) =>
        new(rule, NotificationRuleOrigin.Code, overridesConfiguration);

    private static PublishedNotificationRule Configured(NotificationRule rule) => new(rule, NotificationRuleOrigin.Configuration, OverridesConfiguration: false);
}
