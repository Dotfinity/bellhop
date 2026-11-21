using System.Globalization;
using System.Text;

namespace Bellhop.Hosting;

/// <summary>Reads and quotes the text values of configuration entries, for the readers of keyed sections.</summary>
internal static class ConfigurationText
{
    /// <summary>
    /// Quotes a value from configuration, with each control, format (such as a bidirectional override) and line or
    /// paragraph separator character written as an escape, so a problem's message never carries one into a log.
    /// </summary>
    public static string Quote(string value) => Escape(new StringBuilder(value.Length + 2).Append('"'), value).Append('"').ToString();

    /// <summary>
    /// Writes each control, format and line or paragraph separator character of the value as an escape, as
    /// <see cref="Quote"/> does, without the quotes, so a value from outside carries only visible text into a log line or
    /// a message.
    /// </summary>
    public static string Escape(string value)
    {
        foreach (var c in value)
        {
            if (IsEscaped(c))
            {
                return Escape(new StringBuilder(value.Length + 8), value).ToString();
            }
        }

        return value;
    }

    private static StringBuilder Escape(StringBuilder builder, string value)
    {
        foreach (var c in value)
        {
            if (IsEscaped(c))
            {
                builder.Append(CultureInfo.InvariantCulture, $"\\u{(int)c:x4}");
            }
            else
            {
                builder.Append(c);
            }
        }

        return builder;
    }

    private static bool IsEscaped(char c) =>
        char.IsControl(c) || char.GetUnicodeCategory(c) is UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator;

    /// <summary>
    /// Reads an enum member by its name, ignoring case. Never a number, which would bind any value, defined or not, and
    /// says nothing to whoever reads the entry; nor a comma-separated list, which Enum.TryParse reads as a combination.
    /// </summary>
    public static bool TryReadEnumName<TEnum>(string text, out TEnum value)
        where TEnum : struct, Enum
    {
        var trimmed = text.Trim();
        if (Enum.GetNames<TEnum>().FirstOrDefault(n => string.Equals(n, trimmed, StringComparison.OrdinalIgnoreCase)) is { } name)
        {
            value = Enum.Parse<TEnum>(name);
            return true;
        }

        value = default;
        return false;
    }
}
