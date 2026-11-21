namespace Bellhop.Notifications;

/// <summary>
/// The notification rules the store records as published: those the node that held the notification lease evaluates,
/// as it last published them.
/// </summary>
/// <param name="Node">The id of the node that published them.</param>
/// <param name="PublishedAt">When the store recorded them, by the store's clock.</param>
/// <param name="Rules">The rules, in ordinal order of their names; none when the node evaluates none.</param>
public sealed record NotificationRuleSet(string Node, DateTimeOffset PublishedAt, IReadOnlyList<PublishedNotificationRule> Rules);
