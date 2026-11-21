namespace Bellhop.Notifications;

/// <summary>How a <see cref="NotificationChannel"/> delivers a notification, and so which of its settings it reads.</summary>
public enum NotificationChannelType
{
    /// <summary>
    /// A generic JSON webhook: a POST of a fixed JSON envelope that carries the delivery's id, rule, trigger, subject,
    /// whether it is a test, when it was created, the attempt and the rendered message. Accepted with any 2xx.
    /// </summary>
    Webhook = 0,

    /// <summary>A Slack incoming webhook: a POST of the rendered message as plain text, with no mention or link formed. Accepted with any 2xx.</summary>
    Slack = 1,

    /// <summary>
    /// A Microsoft Teams Workflows webhook: a POST of an Adaptive Card 1.4 that holds the rendered message as plain text.
    /// Accepted with any 2xx.
    /// </summary>
    Teams = 2,

    /// <summary>
    /// The application's logging: one entry at Critical, category <c>Bellhop.Notifications</c>, event 1065
    /// <c>NotificationAlert</c>. Reads no URL and no client; accepted unless the logger throws.
    /// </summary>
    Logger = 3,
}
