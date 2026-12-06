using System.Collections;
using System.Globalization;
using System.Text;
using Bellhop.Serialization;
using Bellhop.Storage;
using Microsoft.Extensions.Logging;

namespace Bellhop.Logging;

/// <summary>Turns one logging call into a captured line that every store can keep.</summary>
internal static class JobLogLineBuilder
{
    /// <summary>The category of a line whose logger has an empty one, which no store keeps.</summary>
    public const string NoCategory = "(none)";

    // The template that MEL's formatted values carry beside the values; the message already holds what it says.
    private const string _originalFormatKey = "{OriginalFormat}";

    private const string _nullItem = "(null)";
    private const string _itemSeparator = ", ";

    /// <summary>
    /// The line, or null when its text alone is longer than <paramref name="budget"/> bytes, so it cannot fit what is
    /// left of the log. A UTF-8 byte count is never below the UTF-16 length, so a text longer than the budget in
    /// characters is over it in bytes too, and a value's items stop being read once that is so. The message, the
    /// exception and every property value are masked by <paramref name="masker"/> before they are counted.
    /// </summary>
    public static JobLogLine? Build<TState>(
        DateTimeOffset at,
        LogLevel level,
        string category,
        TState state,
        Exception? exception,
        Func<TState, Exception?, string>? formatter,
        int attempt,
        long budget,
        SensitiveValueMasker? masker)
    {
        var message = (formatter is null ? state?.ToString() : formatter(state, exception)) ?? string.Empty;
        var exceptionText = exception?.ToString();
        if (masker is not null)
        {
            message = masker.Mask(message);
            exceptionText = masker.Mask(exceptionText);
        }

        var length = (long)message.Length + (exceptionText?.Length ?? 0);
        if (length > budget)
        {
            return null;
        }

        var properties = new List<KeyValuePair<string, string?>>();
        if (state is IEnumerable<KeyValuePair<string, object?>> values)
        {
            foreach (var (key, value) in values)
            {
                if (string.IsNullOrEmpty(key) || key == _originalFormatKey)
                {
                    continue;
                }

                if (!TryRender(value, budget - length, out var text))
                {
                    return null;
                }

                text = masker is null ? text : masker.Mask(text);

                var storableKey = Storable(key, JobLogLine.MaxPropertyKeyLength);
                length += storableKey.Length + (text?.Length ?? 0);
                if (length > budget)
                {
                    return null;
                }

                properties.Add(new(storableKey, text is null ? null : StoreText.Repair(text)));
            }
        }

        return new JobLogLine
        {
            At = at,
            Level = level,
            Category = StorableCategory(category),
            Message = StoreText.Repair(message),
            Properties = properties,
            Exception = exceptionText is null ? null : StoreText.Repair(exceptionText),
            Attempt = attempt,
        };
    }

    /// <summary>
    /// The line kept in place of one that could not be read, as its formatter or a value's ToString threw: it names only
    /// the exception's type, as the exception's message may quote the line's values.
    /// </summary>
    public static JobLogLine Unreadable(DateTimeOffset at, LogLevel level, string category, Exception thrown, int attempt) =>
        new()
        {
            At = at,
            Level = level,
            Category = StorableCategory(category),
            Message = $"(Bellhop could not read this line: {thrown.GetType().FullName ?? thrown.GetType().Name})",
            Attempt = attempt,
        };

    private static string StorableCategory(string category) =>
        string.IsNullOrEmpty(category) ? NoCategory : Storable(category, JobLogLine.MaxCategoryLength);

    /// <summary>The text cut to <paramref name="maxLength"/>, then repaired, so a surrogate pair split by the cut is replaced too.</summary>
    private static string Storable(string text, int maxLength) =>
        StoreText.Repair(text.Length > maxLength ? text[..maxLength] : text);

    /// <summary>A property value as text; false when its items run past <paramref name="budget"/> characters.</summary>
    private static bool TryRender(object? value, long budget, out string? text)
    {
        switch (value)
        {
            case null:
                text = null;
                return true;
            case string s:
                text = s;
                return true;
            case IFormattable formattable:
                text = formattable.ToString(null, CultureInfo.InvariantCulture);
                return true;
            case IEnumerable items:
                return TryJoin(items, budget, out text);
            default:
                text = value.ToString();
                return true;
        }
    }

    private static bool TryJoin(IEnumerable items, long budget, out string? text)
    {
        var joined = new StringBuilder();
        foreach (var item in items)
        {
            if (joined.Length > 0)
            {
                joined.Append(_itemSeparator);
            }

            joined.Append(item switch
            {
                null => _nullItem,
                IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
                _ => item.ToString(),
            });

            // Also ends an enumerable that never ends, which would otherwise hold the application's logging call.
            if (joined.Length > budget)
            {
                text = null;
                return false;
            }
        }

        text = joined.ToString();
        return true;
    }
}
