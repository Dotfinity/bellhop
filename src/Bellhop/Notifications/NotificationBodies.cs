using System.Buffers;
using System.Text.Json;

namespace Bellhop.Notifications;

/// <summary>
/// The JSON bodies the webhook channels post, written with Utf8JsonWriter and its default encoder, which escapes every
/// character outside ASCII and every one HTML treats specially, so no value can break out of its string.
/// </summary>
internal static class NotificationBodies
{
    /// <summary>The media type of every body.</summary>
    public const string MediaType = "application/json";

    /// <summary>
    /// The generic webhook's envelope. <c>deliveryId</c> is the delivery's identity: a delivery may arrive more than once,
    /// so receivers dedupe by it.
    /// </summary>
    public static byte[] Webhook(NotificationRule rule, NotificationDelivery delivery, int attempt)
    {
        var message = NotificationMessage.Render(rule, delivery, static value => value);
        return Write(writer =>
        {
            writer.WriteStartObject();
            writer.WriteNumber("deliveryId", delivery.Id);
            writer.WriteString("rule", delivery.Rule);
            writer.WriteString("trigger", NotificationMessage.TriggerName(rule.Trigger));
            writer.WriteString("subject", delivery.Subject);
            writer.WriteBoolean("isTest", delivery.IsTest);
            writer.WriteBoolean("isDigest", delivery.IsDigest);
            writer.WriteString("createdAt", NotificationMessage.CreatedAt(delivery));
            writer.WriteNumber("attempt", attempt);
            writer.WriteString("message", message);
            writer.WriteEndObject();
        });
    }

    /// <summary>
    /// A Slack incoming webhook's message: plain text with Slack's own escaping, every value defanged, and every
    /// formatting, mention and unfurl turned off.
    /// </summary>
    public static byte[] Slack(NotificationRule rule, NotificationDelivery delivery)
    {
        var text = NotificationMessage.EscapeForSlack(NotificationMessage.Render(rule, delivery, NotificationMessage.Defang));
        return Write(writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("text", text);
            writer.WriteBoolean("mrkdwn", false);
            writer.WriteString("parse", "none");
            writer.WriteBoolean("link_names", false);
            writer.WriteBoolean("unfurl_links", false);
            writer.WriteBoolean("unfurl_media", false);
            writer.WriteEndObject();
        });
    }

    /// <summary>
    /// A Teams Workflows webhook's message: an Adaptive Card 1.4 whose one TextRun, which reads no Markdown, holds the
    /// text, every value defanged.
    /// </summary>
    public static byte[] Teams(NotificationRule rule, NotificationDelivery delivery)
    {
        var text = NotificationMessage.Render(rule, delivery, NotificationMessage.Defang);
        return Write(writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("type", "message");
            writer.WriteStartArray("attachments");
            writer.WriteStartObject();
            writer.WriteString("contentType", "application/vnd.microsoft.card.adaptive");
            writer.WriteStartObject("content");
            writer.WriteString("$schema", "http://adaptivecards.io/schemas/adaptive-card.json");
            writer.WriteString("type", "AdaptiveCard");
            writer.WriteString("version", "1.4");
            writer.WriteStartArray("body");
            writer.WriteStartObject();
            writer.WriteString("type", "RichTextBlock");
            writer.WriteStartArray("inlines");
            writer.WriteStartObject();
            writer.WriteString("type", "TextRun");
            writer.WriteString("text", text);
            writer.WriteEndObject();
            writer.WriteEndArray();
            writer.WriteEndObject();
            writer.WriteEndArray();
            writer.WriteEndObject();
            writer.WriteEndObject();
            writer.WriteEndArray();
            writer.WriteEndObject();
        });
    }

    private static byte[] Write(Action<Utf8JsonWriter> write)
    {
        var buffer = new ArrayBufferWriter<byte>(512);
        using (var writer = new Utf8JsonWriter(buffer))
        {
            write(writer);
        }

        return buffer.WrittenSpan.ToArray();
    }
}
