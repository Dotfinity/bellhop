using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Text;
using Bellhop.Http;

namespace Bellhop.Serialization;

/// <summary>
/// Masks one payload's [Sensitive] values wherever their text appears in another text: a log line, an exception, a
/// parameter. A value is recognised only as it is written in the payload; one the handler formats or transforms
/// otherwise is not. Immutable; safe to use from any thread.
/// </summary>
internal sealed class SensitiveValueMasker
{
    private readonly ImmutableArray<string> _values;

    /// <param name="values">The values to mask, none of them empty.</param>
    public SensitiveValueMasker(IEnumerable<string> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        _values = [.. values.Where(v => !string.IsNullOrEmpty(v)).Distinct(StringComparer.Ordinal)];
    }

    /// <summary>
    /// The text with every occurrence of every value replaced by the mask. Occurrences that overlap or touch are replaced
    /// by one mask, so no part of any value is left. The text itself when no value occurs in it.
    /// </summary>
    [return: NotNullIfNotNull(nameof(text))]
    public string? Mask(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return text;
        }

        List<(int Start, int End)>? found = null;
        foreach (var value in _values)
        {
            for (var at = text.IndexOf(value, StringComparison.Ordinal); at >= 0; at = text.IndexOf(value, at + 1, StringComparison.Ordinal))
            {
                (found ??= []).Add((at, at + value.Length));
            }
        }

        if (found is null)
        {
            return text;
        }

        found.Sort();
        var masked = new StringBuilder(text.Length);
        var written = 0;
        var index = 0;
        while (index < found.Count)
        {
            var (start, end) = found[index++];
            while (index < found.Count && found[index].Start <= end)
            {
                end = Math.Max(end, found[index++].End);
            }

            masked.Append(text, written, start - written).Append(HttpJobMasking.Mask);
            written = end;
        }

        return masked.Append(text, written, text.Length - written).ToString();
    }
}
