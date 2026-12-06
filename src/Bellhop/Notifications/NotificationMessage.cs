using System.Globalization;
using System.Text;
using Bellhop.Hosting;

namespace Bellhop.Notifications;

/// <summary>
/// Renders a delivery's message from its rule's template, or a digest's fixed message, and makes the values it places
/// safe for each channel.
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
/// <para>
/// A digest is not about one subject, so it never uses its rule's template: its message says how many deliveries the
/// cap suppressed and lists their subjects, each placed as a value, up to <see cref="MaxDigestSubjectsLength"/>
/// characters.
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

    /// <summary>How a digest's message starts, a template whose rule and trigger are placed as values.</summary>
    public const string DigestStart = "Bellhop alert digest: notification rule {rule} ({trigger}) suppressed ";

    /// <summary>How the message of a digest that holds no counts ends, after <see cref="DigestStart"/>.</summary>
    public const string DigestWithoutCountsEnd = "deliveries over its cap during its cooldown.";

    /// <summary>What a digest's message says between the count of deliveries and the count of subjects.</summary>
    public const string DigestBetweenCounts = " over its cap during its cooldown, for ";

    /// <summary>What separates the subjects a digest's message lists.</summary>
    public const string DigestSubjectSeparator = ", ";

    /// <summary>
    /// The most characters of subjects, separators included, a digest's message lists, so a message stays within what
    /// a channel takes; the first subject is listed whatever its length, and the rest are counted as more.
    /// </summary>
    public const int MaxDigestSubjectsLength = 3000;

    /// <summary>The format of <c>{createdAt}</c>, and of the webhook envelope's <c>createdAt</c>.</summary>
    public const string TimeFormat = "yyyy-MM-dd'T'HH:mm:ss'Z'";

    /// <summary>The zero-width space that <see cref="Defang"/> inserts.</summary>
    private const char _zeroWidthSpace = '\u200B';

    /// <summary>Renders the message, each value neutralized and then passed through <paramref name="transform"/>.</summary>
    public static string Render(NotificationRule rule, NotificationDelivery delivery, Func<string, string> transform)
    {
        ArgumentNullException.ThrowIfNull(rule);
        ArgumentNullException.ThrowIfNull(delivery);
        ArgumentNullException.ThrowIfNull(transform);
        if (delivery.IsDigest)
        {
            return RenderDigest(rule, delivery, transform);
        }

        var template = rule.Template ?? (delivery.IsTest ? DefaultTestTemplate : DefaultTemplate);
        var builder = new StringBuilder(template.Length + 64);
        if (delivery.IsTest && rule.Template is not null)
        {
            builder.Append(TestPrefix);
        }

        return AppendTemplate(builder, template, rule, delivery, transform).ToString();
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
                builder.Append(_zeroWidthSpace);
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

    private static string RenderDigest(NotificationRule rule, NotificationDelivery delivery, Func<string, string> transform)
    {
        var builder = AppendTemplate(new StringBuilder(DigestStart.Length + 256), DigestStart, rule, delivery, transform);
        if (delivery.Digest is not { } digest)
        {
            return builder.Append(DigestWithoutCountsEnd).ToString();
        }

        builder.Append(Count(digest.SuppressedDeliveries, "delivery", "deliveries"))
            .Append(DigestBetweenCounts)
            .Append(Count(digest.SuppressedSubjects, "subject", "subjects"))
            .Append(": ");
        var listed = 0;
        var length = 0;
        foreach (var subject in digest.Subjects)
        {
            var placed = transform(ConfigurationText.Escape(subject));
            var added = (listed == 0 ? 0 : DigestSubjectSeparator.Length) + placed.Length;
            if (listed > 0 && length + added > MaxDigestSubjectsLength)
            {
                break;
            }

            builder.Append(listed == 0 ? string.Empty : DigestSubjectSeparator).Append(placed);
            length += added;
            listed++;
        }

        if (digest.SuppressedSubjects > listed)
        {
            builder.Append(CultureInfo.InvariantCulture, $" and {digest.SuppressedSubjects - listed} more");
        }

        return builder.Append('.').ToString();
    }

    private static string Count(int count, string one, string many) =>
        string.Create(CultureInfo.InvariantCulture, $"{count} {(count == 1 ? one : many)}");

    /// <summary>Appends a template, each placeholder's value neutralized and then passed through <paramref name="transform"/>.</summary>
    private static StringBuilder AppendTemplate(
        StringBuilder builder, string template, NotificationRule rule, NotificationDelivery delivery, Func<string, string> transform)
    {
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

        return builder.Append(template, at, template.Length - at);
    }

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
