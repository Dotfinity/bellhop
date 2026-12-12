namespace Bellhop.Storage;

/// <summary>The rules for text that every store must be able to keep and compare exactly.</summary>
internal static class StoreText
{
    /// <summary>
    /// Rejects null, empty, too-long text, a NUL character (PostgreSQL text cannot hold one) and an unpaired surrogate
    /// (it has no UTF-8 form). Blank means empty or only white space.
    /// </summary>
    public static void Validate(string? text, int maxLength, bool allowBlank, string paramName)
    {
        ArgumentNullException.ThrowIfNull(text, paramName);
        if (FindProblem(text, maxLength, allowBlank) is { } problem)
        {
            throw new ArgumentException(problem, paramName);
        }
    }

    /// <summary>What <see cref="Validate"/> rejects the text for, or null when it is valid. It never quotes the text.</summary>
    public static string? FindProblem(string text, int maxLength, bool allowBlank)
    {
        if (text.Length == 0 || (!allowBlank && string.IsNullOrWhiteSpace(text)))
        {
            return allowBlank ? "The text is empty." : "The text is empty or white space.";
        }

        if (text.Length > maxLength)
        {
            return $"The text is {text.Length} characters long; at most {maxLength} are allowed.";
        }

        var at = FindUnstorable(text, 0);
        if (at < 0)
        {
            return null;
        }

        return text[at] == '\0'
            ? $"The text holds a NUL character at position {at}."
            : $"The text holds an unpaired surrogate at position {at}.";
    }

    /// <summary>
    /// The text with each NUL character and unpaired surrogate replaced by U+FFFD, so every store can keep it; the same
    /// instance when it holds neither. Length is unchanged, so a limit checked before still holds.
    /// </summary>
    public static string Repair(string text)
    {
        var first = FindUnstorable(text, 0);
        if (first < 0)
        {
            return text;
        }

        return string.Create(text.Length, (text, first), static (chars, state) =>
        {
            var (source, at) = state;
            source.AsSpan().CopyTo(chars);
            while (at >= 0)
            {
                chars[at] = '�';
                at = FindUnstorable(source, at + 1);
            }
        });
    }

    /// <summary>
    /// The text cut to at most <paramref name="maxLength"/> characters, the last of them <paramref name="suffix"/>, never
    /// between the halves of a surrogate pair; the same instance when it fits.
    /// </summary>
    public static string Truncate(string text, int maxLength, string suffix = "")
    {
        if (text.Length <= maxLength)
        {
            return text;
        }

        var keep = maxLength - suffix.Length;
        if (char.IsHighSurrogate(text[keep - 1]))
        {
            keep--;
        }

        return string.Concat(text.AsSpan(0, keep), suffix);
    }

    /// <summary>The position of the first NUL character or unpaired surrogate at or after <paramref name="start"/>; -1 when none.</summary>
    private static int FindUnstorable(string text, int start)
    {
        for (var i = start; i < text.Length; i++)
        {
            var c = text[i];
            if (c == '\0')
            {
                return i;
            }

            if (char.IsHighSurrogate(c) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
            {
                i++;
            }
            else if (char.IsSurrogate(c))
            {
                return i;
            }
        }

        return -1;
    }
}
