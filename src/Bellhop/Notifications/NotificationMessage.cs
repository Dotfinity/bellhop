using System.Globalization;
using System.Text;
using Bellhop.Hosting;

namespace Bellhop.Notifications;

/// <summary>
/// Renders a delivery's message from its rule's template, and makes the values it places safe for each channel.
/// </summary>
/// <remarks>
/// <para>
/// A template is literal text with the placeholders <c>{rule}</c>, <c>{trigger}</c> (the trigger's camelCase name, such
/// as <c>queueDepth</c>), <c>{subject}</c>, <c>{deliveryId}</c> and <c>{createdAt}</c> (UTC, <c>yyyy-MM-ddTHH:mm:ssZ</c>).
/// Anything else, an unknown placeholder included, is literal text, so placeholders added later never change what an
/// older template renders. There is no escape syntax.
/// </para>
/// <para>
/// The literal text is the operator's and is kept as written. Every value placed is untrusted: it is first
/// neutralized, each control, format (bidirectional overrides, zero-width characters) and line or paragraph separator
/// character written as <c>\uXXXX</c>, and then made safe for the channel by the caller's transform.
/// </para>
/// </remarks>
internal static class NotificationMessage
{
    /// <summary>The message of a delivery whose rule has no template.</summary>
    public const string DefaultTemplate = "Bellhop alert: notification rule {rule} ({trigger}) fired for {subject}.";

    /// <summary>The message of a test delivery whose rule has no template.</summary>
    public const string DefaultTestTemplate = "Bellhop test alert for notification rule {rule} ({trigger}), sent with 'send test' on the dashboard.";

    /// <summary>What a test delivery's message starts with when its rule has a template.</summary>
    public const string TestPrefix = "[Test] ";

    /// <summary>The format of <c>{createdAt}</c>, and of the webhook envelope's <c>createdAt</c>.</summary>
    public const string TimeFormat = "yyyy-MM-dd'T'HH:mm:ss'Z'";

    /// <summary>The zero-width space that <see cref="Defang"/> inserts.</summary>
    private const char ZeroWidthSpace = '\u200B';

    /// <summary>Renders the message, each value neutralized and then passed through <paramref name="transform"/>.</summary>
    public static string Render(NotificationRule rule, NotificationDelivery delivery, Func<string, string> transform)
    {
        ArgumentNullException.ThrowIfNull(rule);
        ArgumentNullException.ThrowIfNull(delivery);
        ArgumentNullException.ThrowIfNull(transform);
        var template = rule.Template ?? (delivery.IsTest ? DefaultTestTemplate : DefaultTemplate);
        var builder = new StringBuilder(template.Length + 64);
        if (delivery.IsTest && rule.Template is not null)
        {
            builder.Append(TestPrefix);
        }

        var at = 0;
        while (at < template.Length)
        {
            var open = template.IndexOf('{', at);
            if (open < 0)
            {
                break;
            }

            var close = template.IndexOf('}', open + 1);
            if (close < 0)
            {
                break;
            }

            if (Value(template.AsSpan(open + 1, close - open - 1), rule, delivery) is { } value)
            {
                builder.Append(template, at, open - at).Append(transform(ConfigurationText.Escape(value)));
                at = close + 1;
            }
            else
            {
                // Not a placeholder: the brace is literal, and the next one may open a placeholder.
                builder.Append(template, at, open + 1 - at);
                at = open + 1;
            }
        }

        return builder.Append(template, at, template.Length - at).ToString();
    }

    /// <summary>The trigger's camelCase name, as <c>{trigger}</c> writes it.</summary>
    public static string TriggerName(NotificationTrigger trigger)
    {
        var name = trigger.ToString();
        return string.Concat(char.ToLowerInvariant(name[0]).ToString(), name.AsSpan(1));
    }

    /// <summary>When the delivery was created, as <c>{createdAt}</c> writes it.</summary>
    public static string CreatedAt(NotificationDelivery delivery) =>
        delivery.CreatedAt.UtcDateTime.ToString(TimeFormat, CultureInfo.InvariantCulture);

    /// <summary>
    /// Puts a zero-width space after every <c>.</c>, <c>:</c> and <c>@</c>, so a value cannot become an auto-linked URL,
    /// domain or e-mail address, nor a plain-text mention such as <c>@channel</c>.
    /// </summary>
    public static string Defang(string value)
    {
        if (value.AsSpan().IndexOfAny(".:@") < 0)
        {
            return value;
        }

        var builder = new StringBuilder(value.Length + 8);
        foreach (var c in value)
        {
            builder.Append(c);
            if (c is '.' or ':' or '@')
            {
                builder.Append(ZeroWidthSpace);
            }
        }

        return builder.ToString();
    }

    /// <summary>
    /// Escapes <c>&amp;</c>, <c>&lt;</c> and <c>&gt;</c> as Slack's message text requires, so no control sequence such as
    /// <c>&lt;!channel&gt;</c>, a user mention or a <c>&lt;url|label&gt;</c> link can be formed.
    /// </summary>
    public static string EscapeForSlack(string text) =>
        text.Replace("&", "&amp;", StringComparison.Ordinal)
            .Replace("<", "&lt;", StringComparison.Ordinal)
            .Replace(">", "&gt;", StringComparison.Ordinal);

    private static string? Value(ReadOnlySpan<char> name, NotificationRule rule, NotificationDelivery delivery) => name switch
    {
        "rule" => delivery.Rule,
        "trigger" => TriggerName(rule.Trigger),
        "subject" => delivery.Subject,
        "deliveryId" => delivery.Id.ToString(CultureInfo.InvariantCulture),
        "createdAt" => CreatedAt(delivery),
        _ => null,
    };
}
