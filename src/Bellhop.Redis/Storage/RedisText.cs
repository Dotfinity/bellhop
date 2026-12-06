using System.Globalization;
using System.Text;

namespace Bellhop.Redis.Storage;

/// <summary>
/// How the store writes values into key names and fields: key parts encoded so they hold no colon or brace, lists of
/// texts packed into one field, and times and numbers as decimal integer strings.
/// </summary>
/// <remarks>
/// A packed list is each text as its length in UTF-16 code units, a colon and the text, one after the other, with
/// <c>~</c> for a missing text. Scripts never read one; they only append a field in that form (a state, a lease token).
/// </remarks>
internal static class RedisText
{
    private const char _missing = '~';

    /// <summary>
    /// A user-supplied part of a key name, encoded as docs/redis-key-layout.md says: <c>%</c>, <c>:</c>, <c>{</c> and
    /// <c>}</c> become <c>%25</c>, <c>%3A</c>, <c>%7B</c> and <c>%7D</c>; nothing else changes.
    /// </summary>
    public static string Part(string text)
    {
        if (text.AsSpan().IndexOfAny("%:{}") < 0)
        {
            return text;
        }

        var encoded = new StringBuilder(text.Length + 8);
        foreach (var c in text)
        {
            encoded.Append(c switch
            {
                '%' => "%25",
                ':' => "%3A",
                '{' => "%7B",
                '}' => "%7D",
                _ => c.ToString(),
            });
        }

        return encoded.ToString();
    }

    /// <summary>The text a key part encoded by <see cref="Part"/> stands for.</summary>
    public static string Unpart(string part)
    {
        if (!part.Contains('%', StringComparison.Ordinal))
        {
            return part;
        }

        var decoded = new StringBuilder(part.Length);
        for (var i = 0; i < part.Length; i++)
        {
            var escape = part[i] == '%' && i + 2 < part.Length ? part.Substring(i, 3) : null;
            var c = escape switch
            {
                "%25" => '%',
                "%3A" => ':',
                "%7B" => '{',
                "%7D" => '}',
                _ => (char?)null,
            };
            if (c is { } plain)
            {
                decoded.Append(plain);
                i += 2;
            }
            else
            {
                decoded.Append(part[i]);
            }
        }

        return decoded.ToString();
    }

    /// <summary>Packs texts, null ones included, into one value.</summary>
    public static string Pack(params IEnumerable<string?> texts)
    {
        var packed = new StringBuilder();
        foreach (var text in texts)
        {
            Append(packed, text);
        }

        return packed.ToString();
    }

    /// <summary>Appends one text to a packed value.</summary>
    public static void Append(StringBuilder packed, string? text)
    {
        if (text is null)
        {
            packed.Append(_missing);
            return;
        }

        packed.Append(text.Length.ToString(CultureInfo.InvariantCulture)).Append(':').Append(text);
    }

    /// <summary>The texts of a packed value, in order.</summary>
    /// <exception cref="FormatException">The value is not a packed list.</exception>
    public static IReadOnlyList<string?> Unpack(string packed)
    {
        var texts = new List<string?>();
        var position = 0;
        while (position < packed.Length)
        {
            if (packed[position] == _missing)
            {
                texts.Add(null);
                position++;
                continue;
            }

            var colon = packed.IndexOf(':', position);
            if (colon < 0 || !int.TryParse(packed.AsSpan(position, colon - position), NumberStyles.None, CultureInfo.InvariantCulture, out var length)
                || colon + 1 + length > packed.Length)
            {
                throw new FormatException($"The stored value is not a packed list at position {position}.");
            }

            texts.Add(packed.Substring(colon + 1, length));
            position = colon + 1 + length;
        }

        return texts;
    }

    /// <summary>A time as whole microseconds since the Unix epoch; a finer part is dropped.</summary>
    public static long Microseconds(DateTimeOffset time) => (time.UtcTicks - DateTimeOffset.UnixEpoch.UtcTicks) / TimeSpan.TicksPerMicrosecond;

    /// <summary>A duration as whole microseconds; a finer part is dropped.</summary>
    public static long Microseconds(TimeSpan duration) => duration.Ticks / TimeSpan.TicksPerMicrosecond;

    /// <summary>The time a number of microseconds since the Unix epoch names.</summary>
    public static DateTimeOffset Time(long microseconds) => DateTimeOffset.UnixEpoch.AddTicks(microseconds * TimeSpan.TicksPerMicrosecond);

    /// <summary>A whole number as a decimal string, as every number the store writes is.</summary>
    public static string Integer(long value) => value.ToString(CultureInfo.InvariantCulture);

    /// <summary>A stored decimal integer.</summary>
    /// <exception cref="FormatException">The text is not one.</exception>
    public static long ParseInteger(string text) =>
        long.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var value)
            ? value
            : throw new FormatException($"The stored value \"{text}\" is not a decimal integer.");
}
