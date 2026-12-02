using System.Globalization;
using Bellhop.Notifications;
using StackExchange.Redis;

namespace Bellhop.Redis;

/// <summary>
/// How the store keeps notification rules and deliveries, as docs/redis-key-layout.md lays them out: published rules
/// packed, and a delivery as the fields of its zero-padded id in the deliveries hash, which Scripts/Parts/notify.lua
/// writes.
/// </summary>
internal static class RedisNotificationRecords
{
    /// <summary>What separates the texts of a digest's field; no stored text holds a NUL.</summary>
    private const char Separator = '\0';

    /// <summary>A delivery's id as the store's keys and fields name it: zero-padded to 19 digits, so ordinal order is id order.</summary>
    public static string Id(long id) => id.ToString("D19", CultureInfo.InvariantCulture);

    /// <summary>The fields of a delivery in the deliveries hash, in the order <see cref="Delivery(RedisValue[])"/> reads them.</summary>
    public static RedisValue[] Fields(string id) => [id, id + ":rule", id + ":subject", id + ":node", id + ":error", id + ":digest"];

    /// <summary>
    /// A delivery from its fields as <see cref="Fields"/> lists them, the id first; null when it has no record.
    /// </summary>
    /// <exception cref="FormatException">The record is not one the store writes.</exception>
    public static NotificationDelivery? Delivery(string id, RedisValue[] fields) =>
        fields[0].IsNull ? null : Delivery([id, .. fields]);

    /// <summary>
    /// A delivery as a notification script replies with it: its id, record, rule, subject, node, error and digest.
    /// </summary>
    /// <exception cref="FormatException">The record is not one the store writes.</exception>
    public static NotificationDelivery Delivery(RedisValue[] reply)
    {
        var parts = ((string)reply[1]!).Split(':');
        if (parts.Length != 7)
        {
            throw new FormatException($"The stored notification delivery {reply[0]} is not a record the store writes.");
        }

        var flags = parts[5];
        return new NotificationDelivery
        {
            Id = RedisText.ParseInteger((string)reply[0]!),
            Rule = (string)reply[2]!,
            Subject = (string)reply[3]!,
            State = (NotificationDeliveryState)RedisText.ParseInteger(parts[0]),
            Attempts = (int)RedisText.ParseInteger(parts[1]),
            CreatedAt = RedisText.Time(RedisText.ParseInteger(parts[2])),
            UpdatedAt = RedisText.Time(RedisText.ParseInteger(parts[3])),
            NextAttemptAt = RedisText.Time(RedisText.ParseInteger(parts[4])),
            IsTest = flags.Contains('t', StringComparison.Ordinal),
            IsDigest = flags.Contains('d', StringComparison.Ordinal),
            IsCapped = flags.Contains('c', StringComparison.Ordinal),
            Node = (string)reply[4]!,
            LastError = reply[5].IsNull ? null : (string)reply[5]!,
            Digest = reply[6].IsNull ? null : Digest((string)reply[6]!),
        };
    }

    /// <summary>A delivery from a script's reply of one, as <see cref="Delivery(RedisValue[])"/> reads it.</summary>
    public static NotificationDelivery Delivery(RedisResult reply) => Delivery((RedisValue[])reply!);

    /// <summary>The flags of a delivery's record: <c>t</c> for a test, <c>d</c> for a digest.</summary>
    public static string Flags(bool isTest, bool isDigest) => (isTest ? "t" : "") + (isDigest ? "d" : "");

    /// <summary>The published rules, packed as the rules hash keeps them.</summary>
    public static string PackRules(IEnumerable<PublishedNotificationRule> rules) => RedisText.Pack(rules.Select(published =>
    {
        var rule = published.Rule;
        return RedisText.Pack(
            rule.Name,
            RedisText.Integer((int)rule.Trigger),
            rule.Channel,
            rule.Threshold?.ToString("R", CultureInfo.InvariantCulture),
            rule.Window is { } window ? RedisText.Integer(window.Ticks) : null,
            rule.Tolerance is { } tolerance ? RedisText.Integer(tolerance.Ticks) : null,
            rule.Template,
            RedisText.Integer(rule.Cooldown.Ticks),
            RedisText.Integer((int)published.Origin),
            published.OverridesConfiguration ? "1" : "0");
    }));

    /// <summary>The published rules a packed value holds, in order.</summary>
    /// <exception cref="FormatException">The value is not one the store writes.</exception>
    public static IReadOnlyList<PublishedNotificationRule> UnpackRules(string packed) =>
    [
        .. RedisText.Unpack(packed).Select(record =>
        {
            var parts = RedisText.Unpack(record ?? throw new FormatException("A stored notification rule is missing."));
            if (parts.Count != 10)
            {
                throw new FormatException("A stored notification rule is not a record the store writes.");
            }

            return new PublishedNotificationRule(
                new NotificationRule
                {
                    Name = parts[0]!,
                    Trigger = (NotificationTrigger)RedisText.ParseInteger(parts[1]!),
                    Channel = parts[2]!,
                    Threshold = parts[3] is { } threshold ? double.Parse(threshold, NumberStyles.Float, CultureInfo.InvariantCulture) : null,
                    Window = parts[4] is { } window ? TimeSpan.FromTicks(RedisText.ParseInteger(window)) : null,
                    Tolerance = parts[5] is { } tolerance ? TimeSpan.FromTicks(RedisText.ParseInteger(tolerance)) : null,
                    Template = parts[6],
                    Cooldown = TimeSpan.FromTicks(RedisText.ParseInteger(parts[7]!)),
                },
                (NotificationRuleOrigin)RedisText.ParseInteger(parts[8]!),
                parts[9] == "1");
        }),
    ];

    /// <summary>A digest from its field: the deliveries and distinct subjects the cap suppressed, then the subjects listed.</summary>
    private static NotificationDigest Digest(string field)
    {
        var texts = field.Split(Separator);
        var counts = texts[0].Split(':');
        var subjects = (int)RedisText.ParseInteger(counts[1]);
        return new NotificationDigest
        {
            SuppressedDeliveries = (int)RedisText.ParseInteger(counts[0]),
            SuppressedSubjects = subjects,
            Subjects = subjects == 0 ? [] : texts[1..],
        };
    }
}
